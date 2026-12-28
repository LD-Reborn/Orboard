using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Wake-on-LAN ohne zusätzliche Pakete und ohne elevated Rechte. Die Nachbartabellen-Suche
/// liest ausschließlich die von Linux bereitgestellte ARP-Tabelle.
/// </summary>
public sealed class WakeOnLanService : IWakeOnLanService
{
    private const int WakeOnLanPort = 9;
    private const int MagicPacketLength = 102;
    private const string ArpTablePath = "/proc/net/arp";
    private const int ArpFlagComplete = 0x2;

    public string NormalizeMacAddress(string? macAddress)
    {
        if (!TryNormalizeMacAddress(macAddress, out var normalizedMacAddress))
        {
            throw new ArgumentException(
                "Die MAC-Adresse muss aus sechs Hexadezimalbytes bestehen.",
                nameof(macAddress));
        }

        return normalizedMacAddress;
    }

    public bool TryNormalizeMacAddress(string? macAddress, out string normalizedMacAddress)
    {
        normalizedMacAddress = string.Empty;
        if (string.IsNullOrWhiteSpace(macAddress))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[6];
        if (!TryParseMac(macAddress.Trim(), bytes))
        {
            return false;
        }

        normalizedMacAddress =
            $"{bytes[0]:X2}:{bytes[1]:X2}:{bytes[2]:X2}:{bytes[3]:X2}:{bytes[4]:X2}:{bytes[5]:X2}";
        return true;
    }

    public Task SendAsync(
        WolDevice device,
        string? broadcastAddress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        return SendAsync(device.Mac, broadcastAddress, cancellationToken);
    }

    public async Task SendAsync(
        string macAddress,
        string? broadcastAddress = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedMacAddress = NormalizeMacAddress(macAddress);
        var packet = CreateMagicPacket(normalizedMacAddress);
        var endpoint = CreateBroadcastEndpoint(broadcastAddress);

        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.EnableBroadcast = true;
        var sent = await client.SendAsync(packet, endpoint, cancellationToken).ConfigureAwait(false);
        if (sent != packet.Length)
        {
            throw new IOException("Das Wake-on-LAN-Paket wurde nicht vollständig gesendet.");
        }
    }

    public async Task<string?> FindIpAddressAsync(
        string macAddress,
        CancellationToken cancellationToken = default)
    {
        var normalizedMacAddress = NormalizeMacAddress(macAddress);
        var neighbors = await ReadNeighborTableAsync(cancellationToken).ConfigureAwait(false);
        return neighbors.TryGetValue(normalizedMacAddress, out var ipAddress) ? ipAddress : null;
    }

    public async Task<IReadOnlyList<WolDevice>> ScanAsync(
        IEnumerable<WolDevice> devices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(devices);

        var devicesToScan = new List<(WolDevice Device, string MacAddress)>();
        foreach (var device in devices)
        {
            if (device is null)
            {
                throw new ArgumentException("Die Geräteliste enthält einen null-Eintrag.", nameof(devices));
            }

            devicesToScan.Add((device, NormalizeMacAddress(device.Mac)));
        }

        var neighbors = await ReadNeighborTableAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<WolDevice>();
        foreach (var (device, macAddress) in devicesToScan)
        {
            if (neighbors.TryGetValue(macAddress, out var ipAddress))
            {
                result.Add(CopyDevice(device, macAddress, ipAddress));
            }
        }

        return result;
    }

    public async Task<bool> IsReachableAsync(
        WolDevice device,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var normalizedMacAddress = NormalizeMacAddress(device.Mac);
        var completeNeighbors = await ReadNeighborTableAsync(cancellationToken).ConfigureAwait(false);
        var allNeighbors = await ReadNeighborTableAsync(cancellationToken, includeIncomplete: true)
            .ConfigureAwait(false);
        allNeighbors.TryGetValue(normalizedMacAddress, out var neighborIpAddress);
        var targetIpAddress = string.IsNullOrWhiteSpace(device.Ip) ? neighborIpAddress : device.Ip;
        if (string.IsNullOrWhiteSpace(targetIpAddress))
        {
            return false;
        }

        var (answered, attempted) = await PingAsync(targetIpAddress, cancellationToken).ConfigureAwait(false);
        if (attempted)
        {
            return answered;
        }

        // Wenn Ping auf diesem Host nicht erlaubt ist, bleibt ARP als grober Fallback.
        return completeNeighbors.ContainsKey(normalizedMacAddress);
    }

    public async Task<IReadOnlyList<WolDeviceScanResult>> ScanNetworkAsync(
        CancellationToken cancellationToken = default)
    {
        var neighbors = await ReadNeighborTableAsync(cancellationToken, filterNetworkDevices: true)
            .ConfigureAwait(false);
        var resolved = await Task.WhenAll(neighbors.Select(async entry =>
        {
            var name = await ResolveNameAsync(entry.Value, cancellationToken);
            return (entry.Key, entry.Value, Name: name);
        }));

        var results = resolved.Select(item =>
        {
            var type = WolDeviceTypeClassifier.TypeByName(item.Name);
            if (string.IsNullOrWhiteSpace(type))
            {
                type = WolDeviceTypeClassifier.TypeByOui(item.Key);
            }
            if (string.IsNullOrWhiteSpace(type))
            {
                type = "unbekannt";
            }

            var vendor = WolDeviceTypeClassifier.VendorByOui(item.Key);
            return new WolDeviceScanResult
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? item.Value : item.Name,
                Mac = item.Key,
                Ip = item.Value,
                Type = type,
                TypeName = WolDeviceTypeClassifier.TypeName(type),
                Vendor = vendor,
                Display = WolDeviceTypeClassifier.Display(type, vendor),
                Icon = WolDeviceTypeClassifier.IconFor(item.Key, type),
            };
        }).ToList();

        return results.OrderBy(result =>
            (result.Name == result.Ip ? 2 : 0) + (result.Type == "unbekannt" ? 1 : 0)).ToArray();
    }

    private static async Task<string?> ResolveNameAsync(string ip, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip, timeout.Token);
            var name = entry.HostName?.TrimEnd('.');
            if (string.IsNullOrWhiteSpace(name) ||
                name.Contains(".in-addr.", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".ip6.", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return name;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static HashSet<string> GetOwnMacAddresses()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            var bytes = networkInterface.GetPhysicalAddress().GetAddressBytes();
            if (bytes.Length != 6)
            {
                continue;
            }
            result.Add(string.Join(":", bytes.Select(value => value.ToString("x2", CultureInfo.InvariantCulture))));
        }
        return result;
    }

    private static bool IsVirtualInterface(string name)
    {
        string[] prefixes =
        [
            "docker", "br-", "veth", "virbr", "vnet", "vrrp", "lxc", "flannel",
            "cni", "kube", "tap", "zt", "dummy",
        ];
        return prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] CreateMagicPacket(string normalizedMacAddress)
    {
        Span<byte> macAddress = stackalloc byte[6];
        if (!TryParseMac(normalizedMacAddress, macAddress))
        {
            throw new ArgumentException("Die MAC-Adresse ist ungültig.", nameof(normalizedMacAddress));
        }

        var packet = new byte[MagicPacketLength];
        for (var index = 0; index < 6; index++)
        {
            packet[index] = 0xFF;
        }

        for (var repeat = 0; repeat < 16; repeat++)
        {
            for (var index = 0; index < 6; index++)
            {
                packet[6 + repeat * 6 + index] = macAddress[index];
            }
        }

        return packet;
    }

    private static IPEndPoint CreateBroadcastEndpoint(string? broadcastAddress)
    {
        var address = string.IsNullOrWhiteSpace(broadcastAddress)
            ? IPAddress.Broadcast
            : ParseBroadcastAddress(broadcastAddress);
        return new IPEndPoint(address, WakeOnLanPort);
    }

    private static IPAddress ParseBroadcastAddress(string? broadcastAddress)
    {
        if (!TryParseIPv4(broadcastAddress, out var address) || address is null)
        {
            throw new ArgumentException(
                "Die Broadcast-Adresse muss eine gültige IPv4-Adresse im Punkt-Dezimal-Format sein.",
                nameof(broadcastAddress));
        }

        return address;
    }

    private static bool TryParseIPv4(string? value, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Trim().Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        var octets = new byte[4];
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length is < 1 or > 3)
            {
                return false;
            }

            foreach (var character in part)
            {
                if (character is < '0' or > '9')
                {
                    return false;
                }
            }

            if (!byte.TryParse(
                    part,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var octet))
            {
                return false;
            }

            octets[index] = octet;
        }

        address = new IPAddress(octets);
        return true;
    }

    private static bool TryParseMac(string value, Span<byte> bytes)
    {
        if (bytes.Length < 6)
        {
            return false;
        }

        Span<char> digits = stackalloc char[12];
        switch (value.Length)
        {
            case 12:
                value.AsSpan().CopyTo(digits);
                break;
            case 17:
                var separator = value[2];
                if (separator is not (':' or '-' or '.'))
                {
                    return false;
                }

                for (var index = 0; index < 6; index++)
                {
                    var sourceIndex = index * 3;
                    digits[index * 2] = value[sourceIndex];
                    digits[index * 2 + 1] = value[sourceIndex + 1];
                    if (index < 5 && value[sourceIndex + 2] != separator)
                    {
                        return false;
                    }
                }

                break;
            case 14:
                if (value[4] != '.' || value[9] != '.')
                {
                    return false;
                }

                var digitSourceIndex = 0;
                for (var digitIndex = 0; digitIndex < 12; digitIndex++)
                {
                    if (digitSourceIndex is 4 or 9)
                    {
                        digitSourceIndex++;
                    }

                    digits[digitIndex] = value[digitSourceIndex];
                    digitSourceIndex++;
                }

                break;
            default:
                return false;
        }

        for (var index = 0; index < 6; index++)
        {
            if (!TryParseHexByte(digits.Slice(index * 2, 2), out var parsedByte))
            {
                return false;
            }

            bytes[index] = parsedByte;
        }

        return true;
    }

    private static bool TryParseHexByte(ReadOnlySpan<char> value, out byte result)
    {
        result = 0;
        if (value.Length != 2)
        {
            return false;
        }

        foreach (var character in value)
        {
            var digit = character switch
            {
                >= '0' and <= '9' => character - '0',
                >= 'a' and <= 'f' => character - 'a' + 10,
                >= 'A' and <= 'F' => character - 'A' + 10,
                _ => -1
            };
            if (digit < 0)
            {
                result = 0;
                return false;
            }

            result = (byte)((result << 4) | digit);
        }

        return true;
    }

    private static async Task<(bool Answered, bool Attempted)> PingAsync(
        string ipAddress, CancellationToken cancellationToken)
    {
        if (!TryParseIPv4(ipAddress, out var address) || address is null)
        {
            return (false, false);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsLinux() ? "/usr/bin/ping" : "ping",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-W");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-n");
        startInfo.ArgumentList.Add(address.ToString());

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, false);
        }
        if (process is null)
        {
            return (false, false);
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (process.ExitCode == 0, true);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception)
                {
                    // Der Prozess wird bestmöglich beendet; der Timeout bleibt maßgeblich.
                }
                if (!cancellationToken.IsCancellationRequested)
                {
                    return (false, true);
                }
                throw;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return (false, true);
            }
        }
    }

    private async Task<Dictionary<string, string>> ReadNeighborTableAsync(
        CancellationToken cancellationToken, bool filterNetworkDevices = false,
        bool includeIncomplete = false)
    {
        var neighbors = new Dictionary<string, string>(StringComparer.Ordinal);
        var ownMacs = filterNetworkDevices ? GetOwnMacAddresses() : null;
        if (!OperatingSystem.IsLinux())
        {
            return neighbors;
        }

        string[] lines;
        try
        {
            lines = await File.ReadAllLinesAsync(ArpTablePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Die ARP-Tabelle ist optional und kann ohne zusätzliche Rechte nicht immer lesbar sein.
            return neighbors;
        }

        foreach (var line in lines)
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6
                || !TryParseIPv4(fields[0], out var ipAddress)
                || ipAddress is null
                || !TryParseArpFlags(fields[2], out var flags)
                || (!includeIncomplete && (flags & ArpFlagComplete) == 0)
                || !TryNormalizeMacAddress(fields[3], out var macAddress))
            {
                continue;
            }
            if (string.Equals(macAddress, "00:00:00:00:00:00", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (ownMacs is not null
                && (ownMacs.Contains(macAddress) || IsVirtualInterface(fields[5])))
            {
                continue;
            }

            neighbors[macAddress] = ipAddress.ToString();
        }

        return neighbors;
    }

    private static bool TryParseArpFlags(string value, out int flags)
    {
        flags = 0;
        if (!value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || value.Length <= 2)
        {
            return false;
        }

        return int.TryParse(
            value.AsSpan(2),
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out flags);
    }

    private static WolDevice CopyDevice(WolDevice device, string macAddress, string ipAddress) => new()
    {
        Id = device.Id,
        UserId = device.UserId,
        UserName = device.UserName,
        InstanceId = device.InstanceId,
        Name = device.Name,
        Icon = device.Icon,
        Mac = macAddress,
        Ip = ipAddress,
        Sort = device.Sort,
        Visible = device.Visible
    };
}
