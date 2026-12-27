using System.Globalization;
using System.Text.Json;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

public sealed record CalendarSettingsData(string State, bool Special, bool School);

/// <summary>Baut die Monats-, Tages- und Übersichtsansicht aus expandierten Occurrences.</summary>
public static class CalendarWidgetService
{
    private const int ShownPerDay = 2;
    private const int UpcomingMax = 5;
    private static readonly string[] Weekdays = ["Sonntag", "Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag"];
    private static readonly string[] Months = ["Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember"];

    public static CalendarSettingsData ReadSettings(string? config)
    {
        if (string.IsNullOrWhiteSpace(config)) return new CalendarSettingsData("", false, false);
        try
        {
            using var document = JsonDocument.Parse(config);
            var root = document.RootElement;
            var state = root.TryGetProperty("state", out var stateElement) && stateElement.ValueKind == JsonValueKind.String
                ? stateElement.GetString() ?? ""
                : "";
            var special = root.TryGetProperty("special", out var specialElement) &&
                          specialElement.ValueKind == JsonValueKind.True;
            var school = root.TryGetProperty("school", out var schoolElement) &&
                         schoolElement.ValueKind == JsonValueKind.True;
            return new CalendarSettingsData(state, special, school);
        }
        catch (JsonException)
        {
            return new CalendarSettingsData("", false, false);
        }
    }

    public static IReadOnlyList<CalendarStateOption> States() => GermanHolidayCalendar.States.Select(state =>
        new CalendarStateOption
        {
            Code = GermanHolidayCalendar.GetStateCode(state)[3..],
            Name = StateName(state),
        }).ToList();

    public static CalendarMonthViewModel Build(WidgetInstance instance, IReadOnlyList<CalendarEvent> events,
        IReadOnlyList<SchoolHoliday> schoolHolidays, DateTime now, DateOnly? selectedDay = null,
        DateOnly? requestedMonth = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(schoolHolidays);
        var settings = ReadSettings(instance.Config);
        var state = settings.State.Length > 0 && GermanHolidayCalendar.TryParseState(settings.State, out var parsedState)
            ? parsedState
            : (GermanState?)null;
        var today = DateOnly.FromDateTime(now);
        var month = requestedMonth ?? (selectedDay is { } selected
            ? new DateOnly(selected.Year, selected.Month, 1)
            : new DateOnly(today.Year, today.Month, 1));
        var first = new DateOnly(month.Year, month.Month, 1);
        var next = first.AddMonths(1);
        var from = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        var to = next.AddDays((8 - (int)next.DayOfWeek) % 7);
        var path = $"/w/{instance.Id}/calendar";
        var otherMonth = first.Year != today.Year || first.Month != today.Month;
        var model = new CalendarMonthViewModel
        {
            Path = path,
            Title = $"{Months[first.Month - 1]} {first.Year}",
            Previous = first.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture),
            Next = next.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            NewDay = (selectedDay ?? today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            OtherMonth = otherMonth,
            NeedsState = string.IsNullOrWhiteSpace(settings.State),
        };
        model.Self = selectedDay is null
            ? otherMonth ? $"{path}?month={first:yyyy-MM}" : path
            : $"{path}?day={selectedDay:yyyy-MM-dd}";

        var occurrences = CalendarDocumentService.ExpandEvents(events, from, to);
        var marks = BuildMarks(from, to, state, settings.Special, schoolHolidays);
        var weeks = new List<CalendarWeekViewModel>();
        CalendarWeekViewModel? week = null;
        for (var day = from; day < to; day = day.AddDays(1))
        {
            if (day.DayOfWeek == DayOfWeek.Monday)
            {
                week = new CalendarWeekViewModel { Number = ISOWeek.GetWeekOfYear(day.ToDateTime(TimeOnly.MinValue)) };
                weeks.Add(week);
            }
            var dayOccurrences = occurrences.Where(item => OverlapsDay(item, day)).ToList();
            var cell = new CalendarDayViewModel
            {
                Date = day.ToDateTime(TimeOnly.MinValue),
                Key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Outside = day.Month != first.Month,
                Weekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
                Today = day == today,
                Selected = day == selectedDay,
                Holiday = marks.Holidays.GetValueOrDefault(day),
                Special = marks.Special.GetValueOrDefault(day),
                Vacation = marks.Vacations.FirstOrDefault(item => item.Contains(day))?.Name,
                Entries = dayOccurrences.Select(item => Entry(item, day, today)).ToList(),
            };
            cell.Label = Label(cell);
            if (cell.Selected)
            {
                model.Selected = cell;
                model.SelectedTitle = LongDate(day);
            }
            if (cell.Entries.Count > ShownPerDay && !cell.Selected)
            {
                cell.More = cell.Entries.Count - (ShownPerDay - 1);
                cell.Entries = cell.Entries.Take(ShownPerDay - 1).ToList();
            }
            week!.Days = week.Days.Concat([cell]).ToList();
        }
        model.Weeks = weeks;

        if (model.Selected is null)
        {
            BuildUpcoming(model, events, schoolHolidays, state, settings.Special, now, today);
        }
        return model;
    }

    private static void BuildUpcoming(CalendarMonthViewModel model, IReadOnlyList<CalendarEvent> events,
        IReadOnlyList<SchoolHoliday> schoolHolidays, GermanState? state, bool special, DateTime now, DateOnly today)
    {
        var horizon = today.AddYears(1);
        var start = LocalDateTimeOffset(now);
        var horizonDateTime = horizon.ToDateTime(TimeOnly.MinValue);
        var end = LocalDateTimeOffset(horizonDateTime);
        var found = CalendarDocumentService.ExpandEvents(events, start, end);
        var seen = new HashSet<long>();
        var upcoming = new List<CalendarEntryViewModel>();
        foreach (var occurrence in found)
        {
            if (!seen.Add(occurrence.EventId)) continue;
            var day = DateOnly.FromDateTime(occurrence.LocalStart);
            if (day < today) day = today;
            upcoming.Add(Entry(occurrence, day, today, showDay: true));
            if (upcoming.Count == UpcomingMax) break;
        }
        model.Upcoming = upcoming;

        var marks = BuildMarks(today, horizon, state, special, schoolHolidays);
        for (var day = today; day < horizon; day = day.AddDays(1))
        {
            if (marks.Holidays.TryGetValue(day, out var name))
            {
                model.NextHoliday = $"{ShortDate(day, today)}: {name}";
                break;
            }
        }
        var nextVacation = schoolHolidays
            .Where(item => item.StartDate < horizon && item.EndDateInclusive >= today)
            .OrderBy(item => item.StartDate).FirstOrDefault();
        if (nextVacation is not null)
        {
            model.NextVacation = nextVacation.StartDate <= today
                ? $"{nextVacation.Name} bis {ShortDate(nextVacation.EndDateInclusive, today)}"
                : $"{nextVacation.Name} ab {ShortDate(nextVacation.StartDate, today)}";
        }
    }

    private static DateTimeOffset LocalDateTimeOffset(DateTime value)
    {
        var unspecified = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
    }

    private static CalendarMarks BuildMarks(DateOnly from, DateOnly to, GermanState? state, bool special,
        IReadOnlyList<SchoolHoliday> schoolHolidays)
    {
        var holidays = new Dictionary<DateOnly, string>();
        var specialDays = new Dictionary<DateOnly, string>();
        void Add(IDictionary<DateOnly, string> target, GermanHoliday day)
        {
            if (day.Date < from || day.Date >= to) return;
            target[day.Date] = target.TryGetValue(day.Date, out var old) && old.Length > 0
                ? $"{old}, {day.Name}"
                : day.Name;
        }
        for (var year = from.Year; year <= to.AddDays(-1).Year; year++)
        {
            foreach (var day in GermanHolidayCalendar.GetHolidays(year, state)) Add(holidays, day);
            if (special) foreach (var day in GermanHolidayCalendar.GetSpecialDays(year)) Add(specialDays, day);
        }
        foreach (var pair in specialDays.ToList())
        {
            if (holidays.GetValueOrDefault(pair.Key) == pair.Value) specialDays.Remove(pair.Key);
        }
        return new CalendarMarks(holidays, specialDays, schoolHolidays
            .Where(item => item.StartDate < to && item.EndDateInclusive >= from)
            .OrderBy(item => item.StartDate).ToList());
    }

    private static bool OverlapsDay(CalendarDocumentService.CalendarOccurrenceItem occurrence, DateOnly day)
    {
        var dayStart = day.ToDateTime(TimeOnly.MinValue);
        var dayEnd = dayStart.AddDays(1);
        var start = occurrence.IsAllDay ? occurrence.Start.Date.ToDateTime(TimeOnly.MinValue) : occurrence.LocalStart;
        var end = occurrence.IsAllDay ? occurrence.End.Date.ToDateTime(TimeOnly.MinValue) : occurrence.LocalEnd;
        return start == end ? start >= dayStart && start < dayEnd : start < dayEnd && end > dayStart;
    }

    private static CalendarEntryViewModel Entry(CalendarDocumentService.CalendarOccurrenceItem occurrence,
        DateOnly day, DateOnly today, bool showDay = false)
    {
        var start = occurrence.IsAllDay ? occurrence.Start.Date.ToDateTime(TimeOnly.MinValue) : occurrence.LocalStart;
        var end = occurrence.IsAllDay ? occurrence.End.Date.ToDateTime(TimeOnly.MinValue) : occurrence.LocalEnd;
        var last = end > start ? end.AddSeconds(-1) : start;
        var oneDay = start.Date == last.Date;
        string when;
        if (occurrence.IsAllDay && oneDay) when = "Ganztägig";
        else if (occurrence.IsAllDay) when = $"{start.Day}.{start.Month}. bis {last.Day}.{last.Month}.";
        else if (start == end) when = start.ToString("HH:mm", CultureInfo.InvariantCulture);
        else if (oneDay) when = $"{start:HH:mm}–{end:HH:mm}";
        else when = $"{start.Day}.{start.Month}. {start:HH:mm} bis {last.Day}.{last.Month}. {end:HH:mm}";
        return new CalendarEntryViewModel
        {
            EventId = occurrence.EventId,
            Title = string.IsNullOrWhiteSpace(occurrence.Event.Title) ? "Ohne Titel" : occurrence.Event.Title,
            Location = occurrence.Event.Location,
            Key = occurrence.Key,
            Day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            When = when,
            Time = showDay ? ShortDate(day, today) : !occurrence.IsAllDay && start.Date == day.ToDateTime(TimeOnly.MinValue)
                ? start.ToString("HH:mm", CultureInfo.InvariantCulture)
                : null,
            AllDay = occurrence.IsAllDay,
            Recurring = occurrence.Recurring,
            ShowDay = showDay,
        };
    }

    private static string Label(CalendarDayViewModel cell)
    {
        var parts = new List<string> { LongDate(DateOnly.FromDateTime(cell.Date)) };
        foreach (var name in new[] { cell.Holiday, cell.Special, cell.Vacation })
        {
            if (!string.IsNullOrWhiteSpace(name)) parts.Add(name);
        }
        if (cell.Entries.Count == 1) parts.Add("1 Termin");
        else if (cell.Entries.Count > 1) parts.Add($"{cell.Entries.Count} Termine");
        return string.Join(", ", parts);
    }

    private static string LongDate(DateOnly day) =>
        $"{Weekdays[(int)day.DayOfWeek]}, {day.Day}. {Months[day.Month - 1]}";

    private static string ShortDate(DateOnly day, DateOnly today)
    {
        if (day == today) return "Heute";
        if (day == today.AddDays(1)) return "Morgen";
        var value = $"{Weekdays[(int)day.DayOfWeek][..2]}, {day.Day}. {Months[day.Month - 1]}";
        return day.Year == today.Year ? value : $"{value} {day.Year}";
    }

    private static string StateName(GermanState state) => state switch
    {
        GermanState.BadenWuerttemberg => "Baden-Württemberg",
        GermanState.Bayern => "Bayern",
        GermanState.Berlin => "Berlin",
        GermanState.Brandenburg => "Brandenburg",
        GermanState.Bremen => "Bremen",
        GermanState.Hamburg => "Hamburg",
        GermanState.Hessen => "Hessen",
        GermanState.MecklenburgVorpommern => "Mecklenburg-Vorpommern",
        GermanState.Niedersachsen => "Niedersachsen",
        GermanState.NordrheinWestfalen => "Nordrhein-Westfalen",
        GermanState.RheinlandPfalz => "Rheinland-Pfalz",
        GermanState.Saarland => "Saarland",
        GermanState.Sachsen => "Sachsen",
        GermanState.SachsenAnhalt => "Sachsen-Anhalt",
        GermanState.SchleswigHolstein => "Schleswig-Holstein",
        GermanState.Thueringen => "Thüringen",
        _ => state.ToString(),
    };

    private sealed record CalendarMarks(
        IReadOnlyDictionary<DateOnly, string> Holidays,
        IReadOnlyDictionary<DateOnly, string> Special,
        IReadOnlyList<SchoolHoliday> Vacations);
}
