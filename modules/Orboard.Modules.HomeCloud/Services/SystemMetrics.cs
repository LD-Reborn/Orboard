using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrchardCore.Modules;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Konfiguration für die Systemplatte und den Ort der HomeCloud-Daten.</summary>
public sealed class HomeCloudSystemOptions
{
    /// <summary>Relativ zum Content-Root oder absoluter Pfad der Datenplatte.</summary>
    public string DataPath { get; set; } = "App_Data";
}

/// <summary>Liest die Linux-Werte für CPU, Arbeitsspeicher, Temperatur und Datenträger.</summary>
public sealed class SystemMetricsReader(string root, string dataPath)
{
    private static readonly string[] CpuSensors = ["cpu_thermal", "k10temp", "coretemp"];
    private readonly string _root = root;
    private readonly string _dataPath = dataPath;
    private readonly object _cpuLock = new();
    private ulong _lastBusy;
    private ulong _lastTotal;

    /// <summary>Liest einen vollständigen Snapshot. CPU und RAM sind Pflichtwerte.</summary>
    public SystemSample Read(DateTimeOffset? at = null)
    {
        Exception? cpuError = null;
        Exception? ramError = null;
        var cpu = 0d;
        var ram = new SystemUsage();
        try
        {
            cpu = ReadCpu();
        }
        catch (Exception exception)
        {
            cpuError = exception;
        }

        try
        {
            ram = ReadRam();
        }
        catch (Exception exception)
        {
            ramError = exception;
        }

        var (temperature, hasTemperature) = ReadTemperature();
        var disks = ReadDisks();
        if (cpuError is not null || ramError is not null)
        {
            var errors = new List<Exception>(2);
            if (cpuError is not null) errors.Add(cpuError);
            if (ramError is not null) errors.Add(ramError);
            throw new InvalidOperationException("Systemwerte konnten nicht vollständig gelesen werden.",
                new AggregateException(errors));
        }

        return new SystemSample(at ?? DateTimeOffset.UtcNow, cpu, temperature, hasTemperature, ram, disks);
    }

    /// <summary>Berechnet die CPU-Auslastung seit dem vorherigen Aufruf.</summary>
    public double ReadCpu()
    {
        lock (_cpuLock)
        {
            var line = File.ReadAllText(Path.Combine(_root, "proc", "stat"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 9 || fields[0] != "cpu")
            {
                throw new InvalidDataException($"proc/stat: unerwartete Zeile '{line}'.");
            }

            ulong busy = 0;
            ulong total = 0;
            for (var index = 0; index < 8; index++)
            {
                if (!ulong.TryParse(fields[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                {
                    throw new InvalidDataException("proc/stat: ungültiger CPU-Zähler.");
                }

                total += value;
                // idle (Index 3) und iowait (Index 4) sind keine Auslastung.
                if (index is not (3 or 4)) busy += value;
            }

            var lastBusy = _lastBusy;
            var lastTotal = _lastTotal;
            _lastBusy = busy;
            _lastTotal = total;
            if (total <= lastTotal || busy < lastBusy)
            {
                return 0;
            }

            return Math.Min(100, 100d * (busy - lastBusy) / (total - lastTotal));
        }
    }

    /// <summary>Liest MemTotal und MemAvailable aus proc/meminfo.</summary>
    public SystemUsage ReadRam()
    {
        var values = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Path.Combine(_root, "proc", "meminfo")))
        {
            var separator = line.IndexOf(':');
            if (separator < 0) continue;
            var fields = line[(separator + 1)..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 0 && ulong.TryParse(fields[0], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var value))
            {
                values[line[..separator]] = value;
            }
        }

        values.TryGetValue("MemTotal", out var total);
        values.TryGetValue("MemAvailable", out var available);
        if (total == 0 || available > total || total > long.MaxValue / 1024)
        {
            throw new InvalidDataException("proc/meminfo: MemTotal oder MemAvailable fehlt/ist ungültig.");
        }

        return new SystemUsage((long)(total - available) * 1024, (long)total * 1024);
    }

    /// <summary>Liest einen CPU-Sensor oder den thermischen Fallback.</summary>
    public (double Temperature, bool Available) ReadTemperature()
    {
        var hwmon = Path.Combine(_root, "sys", "class", "hwmon");
        if (Directory.Exists(hwmon))
        {
            foreach (var directory in Directory.EnumerateDirectories(hwmon).OrderBy(path => path, StringComparer.Ordinal))
            {
                var namePath = Path.Combine(directory, "name");
                if (!File.Exists(namePath)) continue;
                var name = File.ReadAllText(namePath).Trim();
                if (!CpuSensors.Contains(name, StringComparer.Ordinal)) continue;
                var (temperature, available) = ReadMilli(Path.Combine(directory, "temp1_input"));
                if (available) return (temperature, true);
            }
        }

        return ReadMilli(Path.Combine(_root, "sys", "class", "thermal", "thermal_zone0", "temp"));
    }

    /// <summary>Liefert System- und gegebenenfalls eine separate Datenplatte.</summary>
    public IReadOnlyList<SystemDisk> ReadDisks()
    {
        var system = ReadDiskUsage(_root);
        var data = ReadDiskUsage(_dataPath);
        if (system is not null && data is not null && !SameDevice(_root, _dataPath))
        {
            return [new SystemDisk("System", system), new SystemDisk("Daten", data)];
        }

        return system is null ? [] : [new SystemDisk("Speicher", system)];
    }

    private static SystemUsage? ReadDiskUsage(string path)
    {
        try
        {
            var drive = new DriveInfo(path);
            if (!drive.IsReady || drive.TotalSize <= 0) return null;
            var total = drive.TotalSize;
            var available = Math.Clamp(drive.AvailableFreeSpace, 0, total);
            return new SystemUsage(total - available, total);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private bool SameDevice(string first, string second)
    {
        try
        {
            return string.Equals(new DriveInfo(first).Name, new DriveInfo(second).Name,
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
        }
    }

    private static (double Temperature, bool Available) ReadMilli(string path)
    {
        try
        {
            var value = File.ReadAllText(path).Trim();
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milli)
                ? ((double)milli / 1000, true)
                : (0, false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (0, false);
        }
    }
}

/// <summary>Thread-sichere, flüchtige Zehn-Minuten-Historie und View-Modell-Erzeugung.</summary>
public sealed class SystemMetricsService(SystemMetricsReader reader)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);
    private readonly object _sync = new();
    private readonly List<SystemSample> _history = [];

    public void PrimeCpu() => reader.ReadCpu();

    public SystemSample Sample()
    {
        var sample = reader.Read();
        Add(sample);
        return sample;
    }

    public void Add(SystemSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_sync)
        {
            while (_history.Count > 0 && sample.At - _history[0].At > Window)
            {
                _history.RemoveAt(0);
            }

            _history.Add(sample);
        }
    }

    public SystemWidgetViewModel GetView(long instanceId, DateTimeOffset? now = null)
    {
        SystemSample[] history;
        lock (_sync)
        {
            history = _history.ToArray();
        }

        return BuildView(history, instanceId, now ?? DateTimeOffset.UtcNow);
    }

    public static SystemWidgetViewModel BuildView(
        IReadOnlyList<SystemSample> history,
        long instanceId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(history);
        var model = new SystemWidgetViewModel { InstanceId = instanceId };
        if (history.Count == 0 || now - history[^1].At > StaleAfter)
        {
            return model;
        }

        var last = history[^1];
        model.Fresh = true;
        model.HasTemp = last.HasTemperature;
        model.Temp = Round(last.Temperature);
        model.Cpu = Round(last.Cpu);
        model.State = model.Temp >= 80 ? "hot" : model.Temp >= 70 ? "warm" : "";
        var ratio = double.IsFinite(last.Temperature)
            ? Math.Clamp((last.Temperature - 20) / 70, 0.04, 1)
            : 0.04;
        model.Level = Round(64 * ratio);
        model.Top = 76 - model.Level;

        var points = new StringBuilder();
        foreach (var point in history)
        {
            var x = 100 - 100 * (last.At - point.At).TotalSeconds / Window.TotalSeconds;
            var y = 23 - 22 * point.Cpu / 100;
            points.Append(x.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
                .Append(y.ToString("0.0", CultureInfo.InvariantCulture)).Append(' ');
            model.Peak = Math.Max(model.Peak, Round(point.Cpu));
        }

        model.Points = points.ToString().Trim();
        model.Meters.Add(new SystemMeter
        {
            Name = "RAM",
            Percent = Round(last.Ram.Percent),
            Detail = Amount(last.Ram.Used, last.Ram.Total, 1L << 30, "GB"),
        });
        foreach (var disk in last.Disks)
        {
            var terabytes = disk.Usage.Total >= 1_000_000_000_000L;
            model.Meters.Add(new SystemMeter
            {
                Name = disk.Name,
                Percent = Round(disk.Usage.Percent),
                Detail = Amount(disk.Usage.Used, disk.Usage.Total,
                    terabytes ? 1_000_000_000_000L : 1_000_000_000L,
                    terabytes ? "TB" : "GB"),
            });
        }

        return model;
    }

    private static int Round(double value) =>
        (int)Math.Round(value, MidpointRounding.AwayFromZero);

    private static string Amount(long used, long total, long unit, string name)
    {
        static string Number(double value) => value >= 100
            ? value.ToString("F0", CultureInfo.InvariantCulture)
            : value.ToString("F1", CultureInfo.InvariantCulture).Replace('.', ',');
        return $"{Number((double)used / unit)} von {Number((double)total / unit)} {name}";
    }
}

/// <summary>Misst unabhängig von Browser-requests im Fünf-Sekunden-Takt.</summary>
public sealed class SystemMetricsSampler(
    SystemMetricsService metrics,
    ILogger<SystemMetricsSampler> logger) : ModularTenantEvents
{
    private CancellationTokenSource? _stop;
    private Task? _runner;

    public override Task ActivatedAsync()
    {
        if (_runner is not null)
        {
            return Task.CompletedTask;
        }

        _stop = new CancellationTokenSource();
        _runner = Task.Run(() => RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public override async Task TerminatingAsync()
    {
        if (_stop is null)
        {
            return;
        }

        _stop.Cancel();
        if (_runner is not null)
        {
            try
            {
                await _runner;
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Der System-Messloop wurde beendet.");
            }
        }

        _stop.Dispose();
        _stop = null;
        _runner = null;
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            metrics.PrimeCpu();
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Der erste CPU-Zählerstand konnte nicht gelesen werden.");
        }

        var failed = false;
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                metrics.Sample();
                failed = false;
            }
            catch (Exception exception)
            {
                if (!failed)
                {
                    logger.LogError(exception, "Systemwerte nicht lesbar");
                }

                failed = true;
            }

            delay = TimeSpan.FromSeconds(5);
        }
    }
}
