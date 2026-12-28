using System.Text.Json;
using Orboard.Modules.HomeCloud.Controllers;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Rendert die View-Modelle der HomeCloud-Widgets unabhängig von einer Controller-Route.</summary>
public sealed class WidgetRenderer(
    HomeCloudStore store,
    IWeatherService weather,
    MarkdownService markdown,
    ISchoolHolidayService schoolHolidayService,
    SystemMetricsService systemMetrics,
    IFileService fileService)
{
    public async Task<WidgetViewModel> RenderAsync(
        WidgetInstance instance,
        HomeCloudUserContext user,
        bool edit,
        CancellationToken ct,
        DateTime? selectedDay = null,
        DateTime? requestedMonth = null)
    {
        var selected = selectedDay is null ? (DateOnly?)null : DateOnly.FromDateTime(selectedDay.Value);
        var month = requestedMonth is null ? (DateOnly?)null : DateOnly.FromDateTime(requestedMonth.Value);
        var model = new WidgetViewModel
        {
            Instance = instance,
            Title = DashboardService.Definition(instance.Type)?.Title ?? instance.Type,
            Edit = edit,
        };
        if (instance.Type is "notes" or "postit")
        {
            var folder = NoteWidgetSettings.ReadFolder(instance.Config);
            model.Folder = folder;
            model.Notes = await store.ListNotesAsync(user.Id, folder, ct);
            if (instance.Type == "postit")
            {
                model.Note = model.Notes.OrderByDescending(note => note.UpdatedAt).FirstOrDefault() ??
                    new Note { Title = "Postit", Folder = folder };
                model.NoteHtml = markdown.ToHtml(model.Note.Body);
            }
        }
        else if (instance.Type == "calendar")
        {
            model.Events = await store.ListAsync<CalendarEvent>(user.Id, HomeCloudKinds.Event, ct);
            model.UserName = user.Name;
            var now = DateTime.Now;
            var schoolHolidays = await LoadCalendarSchoolHolidaysAsync(instance, selected, month,
                now, ct);
            model.Calendar = CalendarWidgetService.Build(instance, model.Events, schoolHolidays, now,
                selected, month);
        }
        else if (instance.Type == "links")
        {
            model.Links = (await store.ListAsync<LinkItem>(user.Id, HomeCloudKinds.Link, ct))
                .Where(link => link.InstanceId == instance.Id).OrderBy(link => link.Sort).ToList();
        }
        else if (instance.Type == "wol")
        {
            model.Devices = (await store.ListAsync<WolDevice>(user.Id, HomeCloudKinds.WolDevice, ct))
                .Where(device => device.InstanceId == instance.Id).OrderBy(device => device.Sort).ToList();
        }
        else if (instance.Type == "weather")
        {
            model.Weather = await LoadWeatherAsync(instance, ct);
            model.WeatherView = WeatherWidgetViewModelFactory.Create(instance, model.Weather);
        }
        else if (instance.Type == "system")
        {
            model.SystemStatus = systemMetrics.GetView(instance.Id);
        }
        else if (instance.Type == "files")
        {
            var widget = new FilesWidgetViewModel
            {
                Writable = fileService is FileService service && service.Writable,
            };
            try
            {
                var entries = await fileService.ListAsync(cancellationToken: ct);
                widget.Entries = entries.Select(entry => new FilesWidgetEntry
                {
                    Name = entry.Name,
                    Path = entry.Path,
                    IsDirectory = entry.IsDirectory,
                    SizeText = entry.IsDirectory ? "" : FilesController.FormatSize(entry.Size),
                    Protected = fileService.IsProtected(entry.Path),
                }).ToArray();
                var space = await fileService.GetSpaceAsync(ct);
                if (space is not null)
                {
                    widget.SpaceText = $"{FilesController.FormatSize(space.Used)} von {FilesController.FormatSize(space.Total)} belegt · {FilesController.FormatSize(space.Free)} frei";
                    widget.SpacePercent = Math.Clamp((int)Math.Round(space.Percent, MidpointRounding.AwayFromZero), 0, 100);
                }
                else
                {
                    widget.Error = "Speicherplatz nicht verfügbar.";
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                widget.Error = exception.Message;
            }

            model.Files = widget;
        }
        return model;
    }

    private async Task<IReadOnlyList<SchoolHoliday>> LoadCalendarSchoolHolidaysAsync(WidgetInstance instance,
        DateOnly? selectedDay, DateOnly? requestedMonth, DateTime now, CancellationToken cancellationToken)
    {
        var settings = CalendarWidgetService.ReadSettings(instance.Config);
        if (!settings.School || !GermanHolidayCalendar.TryParseState(settings.State, out var state)) return [];

        var today = DateOnly.FromDateTime(now);
        var month = requestedMonth ?? (selectedDay is { } selected
            ? new DateOnly(selected.Year, selected.Month, 1)
            : new DateOnly(today.Year, today.Month, 1));
        var first = new DateOnly(month.Year, month.Month, 1);
        var next = first.AddMonths(1);
        var from = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        var to = next.AddDays((8 - (int)next.DayOfWeek) % 7);
        var result = new List<SchoolHoliday>();
        await AddSchoolHolidaysAsync(from, to, state, result, cancellationToken);
        if (selectedDay is null)
        {
            await AddSchoolHolidaysAsync(today, today.AddYears(1), state, result, cancellationToken);
        }
        return result
            .GroupBy(item => item.Id)
            .Select(group => group.First())
            .OrderBy(item => item.StartDate)
            .ToList();
    }

    private async Task AddSchoolHolidaysAsync(DateOnly from, DateOnly toExclusive, GermanState state,
        List<SchoolHoliday> target, CancellationToken cancellationToken)
    {
        if (toExclusive <= from || toExclusive == DateOnly.MaxValue) return;
        try
        {
            var holidays = await schoolHolidayService.GetSchoolHolidaysAsync(state, from,
                toExclusive.AddDays(-1), cancellationToken);
            target.AddRange(holidays);
        }
        catch (SchoolHolidayException)
        {
            // Der Kalender bleibt auch ohne Netzverbindung mit Feiertagen nutzbar.
        }
        catch (ArgumentException)
        {
            // Ein sehr weit entfernter Monatswunsch hat keinen Schulferien-Cache.
        }
    }

    private async Task<WeatherResult?> LoadWeatherAsync(WidgetInstance instance, CancellationToken cancellationToken)
    {
        try
        {
            using var config = JsonDocument.Parse(instance.Config);
            if (!config.RootElement.TryGetProperty("latitude", out var latitude) ||
                !config.RootElement.TryGetProperty("longitude", out var longitude) ||
                !latitude.TryGetDouble(out var lat) || !longitude.TryGetDouble(out var lon))
            {
                return null;
            }
            return await weather.GetWeatherAsync(lat, lon, cancellationToken);
        }
        catch (JsonException)
        {
            return WeatherResult.Failure("Die Wetterkonfiguration ist ungültig.");
        }
    }
}
