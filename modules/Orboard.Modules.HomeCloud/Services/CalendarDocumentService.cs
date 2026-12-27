using System.Globalization;
using System.Text;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Die im Browser bearbeitbaren Angaben eines VEVENT.</summary>
public sealed class CalendarEventDetails
{
    public string Title { get; set; } = "";
    public string Location { get; set; } = "";
    public string Description { get; set; } = "";
    public bool AllDay { get; set; }
    public CalendarDateValue Start { get; set; }
    public CalendarDateValue End { get; set; }
    public string Recurrence { get; set; } = "never";
    public string RecurrenceRule { get; set; } = "";
    public CalendarDateValue? Until { get; set; }
    public IReadOnlyList<CalendarDateValue> ExcludedDates { get; set; } = [];

    public DateTime LocalStart => Start.ToDateTimeOffset(TimeZoneInfo.Local).LocalDateTime;
    public DateTime LocalEnd => End.ToDateTimeOffset(TimeZoneInfo.Local).LocalDateTime;
}

/// <summary>
/// Bearbeitet ein komplettes VCALENDAR, ohne die übrigen VEVENT- und
/// VTIMEZONE-Komponenten zu verwerfen. Das ist wichtig für CalDAV-Termine aus
/// fremden Kalenderprogrammen.
/// </summary>
public static class CalendarDocumentService
{
    private static readonly TimeZoneInfo LocalZone = TimeZoneInfo.Local;

    public static CalendarEventDetails ReadDetails(CalendarEvent calendarEvent)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        if (!string.IsNullOrWhiteSpace(calendarEvent.ICal))
        {
            try
            {
                return ReadDetails(calendarEvent.ICal);
            }
            catch (CalDavValidationException)
            {
                // Alte Datensätze ohne vollständig validierbares ICS bleiben im
                // Formular bearbeitbar; beim Speichern wird dann ein neues ICS erzeugt.
            }
        }

        return FallbackDetails(calendarEvent);
    }

    public static CalendarEventDetails ReadDetails(string source)
    {
        var document = CalDavService.ParseDocument(source);
        var master = Master(document);
        return ReadMaster(document, master);
    }

    /// <summary>Erzeugt aus einem validierten Import-Eintrag eine eigenständige ICS-Ressource.</summary>
    public static string CreateEvent(CalendarEventDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var root = new CalDavService.Component("VCALENDAR");
        root.Properties.Add(Property("VERSION", "2.0", []));
        root.Properties.Add(Property("PRODID", "-//Orboard//HomeCloud//DE", []));
        var component = new CalDavService.Component("VEVENT");
        component.Properties.Add(Property("UID", CalDavService.EscapeText(definition.Uid), []));
        var stamp = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        component.Properties.Add(Property("DTSTAMP", stamp, []));
        component.Properties.Add(Property("SUMMARY", CalDavService.EscapeText(definition.Summary), []));
        if (!string.IsNullOrWhiteSpace(definition.Location))
        {
            component.Properties.Add(Property("LOCATION", CalDavService.EscapeText(definition.Location), []));
        }
        if (!string.IsNullOrWhiteSpace(definition.Description))
        {
            component.Properties.Add(Property("DESCRIPTION", CalDavService.EscapeText(definition.Description), []));
        }
        component.Properties.Add(DateProperty("DTSTART", definition.Start));
        if (definition.Start.IsAllDay || definition.End.ToUniversalTime() != definition.Start.ToUniversalTime())
        {
            component.Properties.Add(DateProperty("DTEND", definition.End));
        }
        if (definition.RecurrenceRule is not null)
        {
            component.Properties.Add(Property("RRULE", definition.RecurrenceRule, []));
        }
        foreach (var excluded in definition.ExcludedDates)
        {
            component.Properties.Add(DateProperty("EXDATE", excluded));
        }
        root.Children.Add(component);
        return CalDavService.WriteDocument(new CalDavService.Document(root));
    }

    /// <summary>Übernimmt die aus ICS abgeleiteten Metadaten in den Store-Datensatz.</summary>
    public static void ApplyDetails(CalendarEvent calendarEvent, string source)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        var details = ReadDetails(source);
        calendarEvent.Title = details.Title;
        calendarEvent.Location = details.Location;
        calendarEvent.Description = details.Description;
        calendarEvent.AllDay = details.AllDay;
        calendarEvent.Recurrence = details.Recurrence;
        calendarEvent.RecurrenceRule = details.RecurrenceRule;
        calendarEvent.Until = details.Until?.ToDateTimeOffset(LocalZone);
        calendarEvent.StartsAt = details.Start.ToDateTimeOffset(LocalZone);
        calendarEvent.EndsAt = details.End.ToDateTimeOffset(LocalZone);
        calendarEvent.ExcludedDates = string.Join(",", details.ExcludedDates.Select(value => OccurrenceKey(value)));
        var master = Master(CalDavService.ParseDocument(source));
        calendarEvent.Uid = Optional(master, "UID")?.TextValue() ?? calendarEvent.Uid;
    }

    /// <summary>
    /// Aktualisiert nur Titel, Ort, Notiz, Zeit und Wiederholung des Masters.
    /// Alle übrigen Komponenten und Eigenschaften bleiben erhalten.
    /// </summary>
    public static string UpdateEvent(string source, EventInput input, DateTime start, DateTime end)
    {
        ArgumentNullException.ThrowIfNull(input);
        var document = CalDavService.ParseDocument(source);
        var master = Master(document);
        var old = ReadMaster(document, master);

        SetText(master, "SUMMARY", input.Title.Trim());
        SetText(master, "LOCATION", input.Location.Trim());
        SetText(master, "DESCRIPTION", input.Description.Trim());

        var newStart = DateValue(start, input.AllDay);
        var newEnd = DateValue(end, input.AllDay);
        if (!SameInstant(old.Start, newStart) || !SameInstant(old.End, newEnd) ||
            old.Start.IsAllDay != newStart.IsAllDay)
        {
            if (old.Start.IsAllDay == newStart.IsAllDay)
            {
                ShiftExceptions(document, master, old.Start, newStart);
            }
            SetDate(master, "DTSTART", newStart);
            SetDate(master, "DTEND", newEnd);
            Remove(master, "DURATION");
        }

        UpdateRecurrence(document, master, old, input, newStart);
        DropStaleOverrides(document);
        Touch(master);
        return CalDavService.WriteDocument(document);
    }

    /// <summary>
    /// Streicht genau eine Occurrence über EXDATE. occurrence verwendet dasselbe
    /// Schlüsselformat wie die Kalenderansicht: Datum bzw. UTC-Zeitpunkt.
    /// </summary>
    public static string ExcludeOccurrence(string source, string occurrence)
    {
        var document = CalDavService.ParseDocument(source);
        var master = Master(document);
        var startProperty = Required(master, "DTSTART");
        var start = ParseDateValue(startProperty);
        if (Optional(master, "RRULE") is null && Optional(master, "RDATE") is null)
        {
            throw new CalDavValidationException("Dieser Termin hat keine Wiederholung.");
        }

        var excluded = ParseOccurrenceKey(occurrence, start);
        if (excluded.IsAllDay != start.IsAllDay)
        {
            throw new CalDavValidationException("Die ausgeschlossene Wiederholung hat einen anderen Werttyp.");
        }

        master.Properties.Add(DateProperty("EXDATE", excluded));
        DropStaleOverrides(document);

        Touch(master);
        return CalDavService.WriteDocument(document);
    }

    public static string OccurrenceKey(CalendarDateValue value, TimeZoneInfo? timeZone = null)
    {
        if (value.IsAllDay) return value.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return value.ToUniversalTime(timeZone ?? LocalZone).UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>Eine expandierte Termininstanz mit ihrem stabilen Wiederholungsschlüssel.</summary>
    public sealed record CalendarOccurrenceItem(
        long EventId,
        CalendarEventDetails Event,
        CalendarDateValue Start,
        CalendarDateValue End,
        string Key,
        bool Recurring)
    {
        public bool IsAllDay => Start.IsAllDay;
        public DateTime LocalStart => Start.ToDateTimeOffset(TimeZoneInfo.Local).LocalDateTime;
        public DateTime LocalEnd => End.ToDateTimeOffset(TimeZoneInfo.Local).LocalDateTime;
    }

    /// <summary>
    /// Expandiert einen gespeicherten Termin einschließlich RDATE und einzelner
    /// geänderter oder stornierter Wiederholungen.
    /// </summary>
    public static IReadOnlyList<CalendarOccurrenceItem> Expand(
        CalendarEvent calendarEvent, DateOnly rangeStart, DateOnly rangeEndExclusive,
        TimeZoneInfo? floatingTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        if (rangeEndExclusive <= rangeStart) throw new ArgumentException("Der Bereich ist leer.", nameof(rangeEndExclusive));
        var document = CalDavService.ParseDocument(calendarEvent.ICal);
        var events = document.Root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
        var master = events.FirstOrDefault(component => Optional(component, "RECURRENCE-ID") is null);
        var overrides = events.Where(component => Optional(component, "RECURRENCE-ID") is not null).ToList();
        var zone = floatingTimeZone ?? LocalZone;
        var result = new List<CalendarOccurrenceItem>();
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in overrides)
        {
            try
            {
                changed.Add(OccurrenceKey(ParseDateValue(Required(component, "RECURRENCE-ID")), zone));
            }
            catch (CalDavValidationException)
            {
            }
        }

        if (master is not null)
        {
            var details = ReadMaster(document, master);
            var recurring = Optional(master, "RRULE") is not null || Optional(master, "RDATE") is not null;
            var cancelled = string.Equals(Optional(master, "STATUS")?.TextValue(), "CANCELLED",
                StringComparison.OrdinalIgnoreCase);
            if (!cancelled)
            {
                var definition = new CalendarEventDefinition(
                    Optional(master, "UID")?.TextValue() ?? calendarEvent.Uid,
                    details.Start, details.End, details.Title, details.Location, details.Description,
                    Optional(master, "RRULE")?.Value, details.ExcludedDates);
                try
                {
                    var expanded = details.AllDay
                        ? CalendarRecurrenceExpander.ExpandAllDay(definition, rangeStart, rangeEndExclusive)
                        : CalendarRecurrenceExpander.Expand(definition, RangeStart(rangeStart, zone),
                            RangeEnd(rangeEndExclusive, zone), floatingTimeZone: zone);
                    foreach (var occurrence in expanded)
                    {
                        AddOccurrence(result, calendarEvent.Id, details, occurrence.Start, occurrence.End,
                            OccurrenceKey(occurrence.Start, zone), recurring, changed, details.ExcludedDates,
                            rangeStart, rangeEndExclusive, zone);
                    }
                }
                catch (Exception exception) when (exception is CalendarRecurrenceException or ArgumentException)
                {
                    // Eine fremde, nicht unterstützte Regel darf nicht die gesamte
                    // Kalenderansicht zum Absturz bringen. Der erste Termin bleibt sichtbar.
                    AddOccurrence(result, calendarEvent.Id, details, details.Start, details.End,
                        OccurrenceKey(details.Start, zone), recurring, changed, details.ExcludedDates,
                        rangeStart, rangeEndExclusive, zone);
                }

                foreach (var property in master.Properties.Where(property =>
                             property.Name.Equals("RDATE", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var raw in property.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        CalendarDateValue additional;
                        try
                        {
                            additional = ParseDateValue(property.WithValue(raw.Trim()));
                        }
                        catch (CalDavValidationException)
                        {
                            continue;
                        }
                        if (additional.IsAllDay != details.AllDay) continue;
                        var additionalEnd = ShiftEnd(details, additional);
                        AddOccurrence(result, calendarEvent.Id, details, additional, additionalEnd,
                            OccurrenceKey(additional, zone), recurring, changed, details.ExcludedDates,
                            rangeStart, rangeEndExclusive, zone);
                    }
                }
            }
        }

        foreach (var component in overrides)
        {
            CalendarDateValue original;
            try
            {
                original = ParseDateValue(Required(component, "RECURRENCE-ID"));
            }
            catch (CalDavValidationException)
            {
                continue;
            }
            if (string.Equals(Optional(component, "STATUS")?.TextValue(), "CANCELLED",
                    StringComparison.OrdinalIgnoreCase)) continue;
            CalendarEventDetails overrideDetails;
            try
            {
                overrideDetails = ReadMaster(document, component);
            }
            catch (CalDavValidationException)
            {
                continue;
            }
            AddOccurrence(result, calendarEvent.Id, overrideDetails, overrideDetails.Start, overrideDetails.End,
                OccurrenceKey(original, zone), recurring: true, changed: null, excludedDates: [],
                rangeStart, rangeEndExclusive, zone);
        }

        return result
            .GroupBy(item => (item.EventId, item.Key))
            .Select(group => group.First())
            .OrderBy(item => item.Start.ToUniversalTime(zone))
            .ThenBy(item => item.IsAllDay ? 0 : 1)
            .ThenBy(item => item.Event.Title, StringComparer.Ordinal)
            .Take(CalendarLimits.MaxRecurrenceExpansionSteps)
            .ToList();
    }

    /// <summary>Expandiert einen Termin für einen genauen, halboffenen UTC-Zeitbereich.</summary>
    public static IReadOnlyList<CalendarOccurrenceItem> Expand(
        CalendarEvent calendarEvent, DateTimeOffset rangeStart, DateTimeOffset rangeEndExclusive,
        TimeZoneInfo? floatingTimeZone = null)
    {
        if (rangeEndExclusive <= rangeStart) throw new ArgumentException("Der Bereich ist leer.", nameof(rangeEndExclusive));
        var zone = floatingTimeZone ?? LocalZone;
        var localStart = TimeZoneInfo.ConvertTime(rangeStart, zone);
        var localEnd = TimeZoneInfo.ConvertTime(rangeEndExclusive, zone);
        var dateStart = DateOnly.FromDateTime(localStart.DateTime);
        var dateEnd = DateOnly.FromDateTime(localEnd.DateTime);
        if (dateEnd == DateOnly.MaxValue) throw new ArgumentOutOfRangeException(nameof(rangeEndExclusive));
        var candidates = Expand(calendarEvent, dateStart, dateEnd.AddDays(1), zone);
        return candidates.Where(item => OverlapsInstant(item.Start, item.End, rangeStart, rangeEndExclusive, zone)).ToList();
    }

    /// <summary>
    /// Expandiert mehrere Termine und fängt defekte Alt-Datensätze ab. Für einen
    /// nicht lesbaren ICS-Text bleibt der gespeicherte erste Termin sichtbar.
    /// </summary>
    public static IReadOnlyList<CalendarOccurrenceItem> ExpandEvents(
        IEnumerable<CalendarEvent> events, DateOnly rangeStart, DateOnly rangeEndExclusive,
        TimeZoneInfo? floatingTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var zone = floatingTimeZone ?? LocalZone;
        var result = new List<CalendarOccurrenceItem>();
        foreach (var calendarEvent in events)
        {
            try
            {
                result.AddRange(Expand(calendarEvent, rangeStart, rangeEndExclusive, zone));
            }
            catch (CalDavValidationException)
            {
                AddFallback(result, calendarEvent, rangeStart, rangeEndExclusive, zone);
            }
        }
        return Order(result, zone);
    }

    /// <summary>Genauzeit-Version von <see cref="ExpandEvents"/> für CalDAV und MCP.</summary>
    public static IReadOnlyList<CalendarOccurrenceItem> ExpandEvents(
        IEnumerable<CalendarEvent> events, DateTimeOffset rangeStart, DateTimeOffset rangeEndExclusive,
        TimeZoneInfo? floatingTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (rangeEndExclusive <= rangeStart) throw new ArgumentException("Der Bereich ist leer.", nameof(rangeEndExclusive));
        var zone = floatingTimeZone ?? LocalZone;
        var result = new List<CalendarOccurrenceItem>();
        foreach (var calendarEvent in events)
        {
            try
            {
                result.AddRange(Expand(calendarEvent, rangeStart, rangeEndExclusive, zone));
            }
            catch (CalDavValidationException)
            {
                var localStart = TimeZoneInfo.ConvertTime(rangeStart, zone);
                var localEnd = TimeZoneInfo.ConvertTime(rangeEndExclusive, zone);
                var dateStart = DateOnly.FromDateTime(localStart.DateTime);
                var dateEnd = DateOnly.FromDateTime(localEnd.DateTime);
                if (dateEnd == DateOnly.MaxValue) throw new ArgumentOutOfRangeException(nameof(rangeEndExclusive));
                AddFallback(result, calendarEvent, dateStart, dateEnd.AddDays(1), zone);
            }
        }
        return Order(result, zone)
            .Where(item => OverlapsInstant(item.Start, item.End, rangeStart, rangeEndExclusive, zone))
            .ToList();
    }

    private static IReadOnlyList<CalendarOccurrenceItem> Order(
        IEnumerable<CalendarOccurrenceItem> items, TimeZoneInfo zone) => items
        .GroupBy(item => (item.EventId, item.Key))
        .Select(group => group.First())
        .OrderBy(item => item.Start.ToUniversalTime(zone))
        .ThenBy(item => item.IsAllDay ? 0 : 1)
        .ThenBy(item => item.Event.Title, StringComparer.Ordinal)
        .Take(CalendarLimits.MaxRecurrenceExpansionSteps)
        .ToList();

    private static void AddFallback(List<CalendarOccurrenceItem> result, CalendarEvent calendarEvent,
        DateOnly rangeStart, DateOnly rangeEndExclusive, TimeZoneInfo zone)
    {
        var details = ReadDetails(calendarEvent);
        if (!Overlaps(details.Start, details.End, rangeStart, rangeEndExclusive, zone)) return;
        result.Add(new CalendarOccurrenceItem(calendarEvent.Id, details, details.Start, details.End,
            OccurrenceKey(details.Start, zone), Recurring: false));
    }

    private static bool OverlapsInstant(CalendarDateValue start, CalendarDateValue end,
        DateTimeOffset rangeStart, DateTimeOffset rangeEndExclusive, TimeZoneInfo zone)
    {
        var occurrenceStart = start.ToUniversalTime(zone).ToUniversalTime();
        var occurrenceEnd = end.ToUniversalTime(zone).ToUniversalTime();
        return occurrenceStart < rangeEndExclusive &&
               (occurrenceEnd > rangeStart || occurrenceEnd == occurrenceStart && occurrenceStart >= rangeStart);
    }

    private static void AddOccurrence(
        List<CalendarOccurrenceItem> result, long eventId, CalendarEventDetails details,
        CalendarDateValue start, CalendarDateValue end, string key, bool recurring,
        HashSet<string>? changed, IReadOnlyList<CalendarDateValue> excludedDates,
        DateOnly rangeStart, DateOnly rangeEndExclusive, TimeZoneInfo zone)
    {
        if (changed?.Contains(key) == true || IsExcluded(start, excludedDates, zone)) return;
        if (!Overlaps(start, end, rangeStart, rangeEndExclusive, zone)) return;
        result.Add(new CalendarOccurrenceItem(eventId, details, start, end, key, recurring));
    }

    private static bool IsExcluded(CalendarDateValue start, IReadOnlyList<CalendarDateValue> excludedDates,
        TimeZoneInfo zone)
    {
        foreach (var excluded in excludedDates)
        {
            if (excluded.IsAllDay)
            {
                if (excluded.Date == start.Date) return true;
            }
            else if (!start.IsAllDay && excluded.ToUniversalTime(zone) == start.ToUniversalTime(zone))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Overlaps(CalendarDateValue start, CalendarDateValue end,
        DateOnly rangeStart, DateOnly rangeEndExclusive, TimeZoneInfo zone)
    {
        if (start.IsAllDay)
        {
            return start.Date < rangeEndExclusive && end.Date > rangeStart;
        }
        var from = RangeStart(rangeStart, zone).ToUniversalTime();
        var to = RangeEnd(rangeEndExclusive, zone).ToUniversalTime();
        var occurrenceStart = start.ToUniversalTime(zone);
        var occurrenceEnd = end.ToUniversalTime(zone);
        return occurrenceStart < to &&
               (occurrenceEnd > from || occurrenceEnd == occurrenceStart && occurrenceStart >= from);
    }

    private static DateTimeOffset RangeStart(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static DateTimeOffset RangeEnd(DateOnly date, TimeZoneInfo zone) => RangeStart(date, zone);

    private static CalendarDateValue ShiftEnd(CalendarEventDetails details, CalendarDateValue start)
    {
        if (details.AllDay)
        {
            var days = details.End.Date.DayNumber - details.Start.Date.DayNumber;
            return CalendarDateValue.FromDate(start.Date.AddDays(days));
        }
        var duration = details.Start.Kind == CalendarDateValueKind.Floating
            ? details.End.LocalDateTime - details.Start.LocalDateTime
            : details.End.Value - details.Start.Value;
        return AddDuration(start, duration);
    }

    private static CalendarEventDetails FallbackDetails(CalendarEvent calendarEvent)
    {
        var start = calendarEvent.AllDay
            ? CalendarDateValue.FromDate(DateOnly.FromDateTime(calendarEvent.StartsAt.LocalDateTime))
            : CalendarDateValue.FromFloating(calendarEvent.StartsAt.LocalDateTime);
        var end = calendarEvent.EndsAt is { } entityEnd
            ? calendarEvent.AllDay
                ? CalendarDateValue.FromDate(DateOnly.FromDateTime(entityEnd.LocalDateTime))
                : CalendarDateValue.FromFloating(entityEnd.LocalDateTime)
            : start.IsAllDay ? CalendarDateValue.FromDate(start.Date.AddDays(1)) : start;
        return new CalendarEventDetails
        {
            Title = calendarEvent.Title,
            Location = calendarEvent.Location,
            Description = calendarEvent.Description,
            AllDay = calendarEvent.AllDay,
            Start = start,
            End = end,
            Recurrence = calendarEvent.Recurrence,
            RecurrenceRule = calendarEvent.RecurrenceRule,
            Until = calendarEvent.Until is { } until
                ? CalendarDateValue.FromDate(DateOnly.FromDateTime(until.LocalDateTime))
                : null,
        };
    }

    private static CalendarEventDetails ReadMaster(CalDavService.Document document, CalDavService.Component master)
    {
        var start = ParseDateValue(Required(master, "DTSTART"));
        var endProperty = Optional(master, "DTEND");
        var durationProperty = Optional(master, "DURATION");
        if (endProperty is not null && durationProperty is not null)
        {
            throw new CalDavValidationException("DTEND und DURATION dürfen nicht gemeinsam auftreten.");
        }

        CalendarDateValue? end = endProperty is null ? null : ParseDateValue(endProperty);
        if (end is not null && end.Value.IsAllDay != start.IsAllDay)
        {
            throw new CalDavValidationException("DTSTART und DTEND müssen denselben Werttyp haben.");
        }
        if (durationProperty is not null)
        {
            var duration = CalDavService.ParseDuration(durationProperty.Value);
            if (duration <= TimeSpan.Zero) throw new CalDavValidationException("DURATION muss positiv sein.");
            end = AddDuration(start, duration);
        }
        end ??= start.IsAllDay ? CalendarDateValue.FromDate(start.Date.AddDays(1)) : start;

        var rule = Optional(master, "RRULE");
        var recurrenceDates = Optional(master, "RDATE");
        var (recurrence, recurrenceRule, until) = ClassifyRecurrence(rule, recurrenceDates, start);
        var excluded = new List<CalendarDateValue>();
        foreach (var property in master.Properties.Where(property =>
                     property.Name.Equals("EXDATE", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var raw in property.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    excluded.Add(ParseDateValue(property.WithValue(raw.Trim())));
                }
                catch (CalDavValidationException)
                {
                    // Ein einzelner fehlerhafter Ausschluss verhindert nicht das
                    // Bearbeiten der übrigen Terminangaben.
                }
            }
        }

        return new CalendarEventDetails
        {
            Title = Optional(master, "SUMMARY")?.TextValue() ?? "",
            Location = Optional(master, "LOCATION")?.TextValue() ?? "",
            Description = Optional(master, "DESCRIPTION")?.TextValue() ?? "",
            AllDay = start.IsAllDay,
            Start = start,
            End = end.Value,
            Recurrence = recurrence,
            RecurrenceRule = recurrenceRule,
            Until = until,
            ExcludedDates = excluded,
        };
    }

    private static CalDavService.Component Master(CalDavService.Document document)
    {
        var events = document.Root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
        var master = events.FirstOrDefault(component => Optional(component, "RECURRENCE-ID") is null)
                     ?? events.FirstOrDefault()
                     ?? throw new CalDavValidationException("Das VCALENDAR enthält keinen VEVENT.");
        return master;
    }

    private static (string Recurrence, string Rule, CalendarDateValue? Until) ClassifyRecurrence(
        CalDavService.ContentLine? ruleProperty, CalDavService.ContentLine? recurrenceDates,
        CalendarDateValue start)
    {
        if (ruleProperty is null)
        {
            return recurrenceDates is null
                ? ("never", "", null)
                : ("custom", "", null);
        }

        var rawRule = ruleProperty.Value.Trim();
        var parts = rawRule.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(part => part.Length == 2)
            .ToDictionary(part => part[0].ToUpperInvariant(), part => part[1].ToUpperInvariant(),
                StringComparer.Ordinal);
        if (!parts.TryGetValue("FREQ", out var frequency)) return ("custom", rawRule, null);

        CalendarDateValue? until = null;
        if (parts.TryGetValue("UNTIL", out var untilText))
        {
            try
            {
                until = ParseUntil(untilText, start);
            }
            catch (CalDavValidationException)
            {
                return ("custom", rawRule, null);
            }
        }

        parts.Remove("UNTIL");
        parts.Remove("WKST");
        if (parts.TryGetValue("INTERVAL", out var interval) && interval == "1") parts.Remove("INTERVAL");
        if (frequency == "WEEKLY" && parts.TryGetValue("BYDAY", out var byDay) &&
            byDay == WeekdayCode(start.LocalDateTime.DayOfWeek))
        {
            parts.Remove("BYDAY");
        }

        var expected = frequency switch
        {
            "DAILY" => "FREQ=DAILY",
            "WEEKLY" => "FREQ=WEEKLY",
            "MONTHLY" => "FREQ=MONTHLY",
            "YEARLY" => "FREQ=YEARLY",
            _ => "",
        };
        if (expected.Length == 0) return ("custom", rawRule, null);
        if (parts.Count == 1 && parts["FREQ"] == frequency)
        {
            var repeat = frequency switch
            {
                "DAILY" => "daily",
                "WEEKLY" when parts.TryGetValue("INTERVAL", out var value) && value == "2" => "biweekly",
                "WEEKLY" => "weekly",
                "MONTHLY" => "monthly",
                "YEARLY" => "yearly",
                _ => "custom",
            };
            // INTERVAL=2 wurde oben nur bei 1 entfernt; für biweekly ist sie
            // daher noch vorhanden und die Regel gilt als individuell.
            if (repeat == "biweekly") return ("custom", rawRule, null);
            return (repeat, rawRule, until);
        }

        // Die Standardregel alle zwei Wochen wird ausdrücklich erkannt.
        if (frequency == "WEEKLY" && parts.Count == 2 &&
            parts.TryGetValue("INTERVAL", out var biweeklyInterval) && biweeklyInterval == "2")
        {
            return ("biweekly", rawRule, until);
        }
        return ("custom", rawRule, null);
    }

    private static string WeekdayCode(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => "SU",
        DayOfWeek.Monday => "MO",
        DayOfWeek.Tuesday => "TU",
        DayOfWeek.Wednesday => "WE",
        DayOfWeek.Thursday => "TH",
        DayOfWeek.Friday => "FR",
        DayOfWeek.Saturday => "SA",
        _ => "",
    };

    private static CalendarDateValue DateValue(DateTime value, bool allDay)
    {
        value = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        if (allDay) return CalendarDateValue.FromDate(DateOnly.FromDateTime(value));
        if (LocalZone.IsInvalidTime(value)) return CalendarDateValue.FromFloating(value);
        return CalendarDateValue.FromTimeZone(value, LocalZone.Id, LocalZone);
    }

    private static bool SameInstant(CalendarDateValue left, CalendarDateValue right)
    {
        if (left.IsAllDay || right.IsAllDay) return left.IsAllDay == right.IsAllDay && left.Date == right.Date;
        return left.ToUniversalTime(LocalZone) == right.ToUniversalTime(LocalZone);
    }

    private static bool SameOccurrence(CalendarDateValue left, CalendarDateValue right)
    {
        if (left.IsAllDay || right.IsAllDay) return left.IsAllDay == right.IsAllDay && left.Date == right.Date;
        return left.ToUniversalTime(LocalZone) == right.ToUniversalTime(LocalZone);
    }

    private static CalendarDateValue ParseOccurrenceKey(string value, CalendarDateValue start)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new CalDavValidationException("Die Wiederholung fehlt.");
        value = value.Trim();
        if (start.IsAllDay)
        {
            if (!DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw new CalDavValidationException("Ungültiger ganztägiger Wiederholungsschlüssel.");
            }
            return CalendarDateValue.FromDate(date);
        }

        if (!DateTimeOffset.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
        {
            throw new CalDavValidationException("Ungültiger UTC-Wiederholungsschlüssel.");
        }
        if (start.Kind == CalendarDateValueKind.Zoned)
        {
            var zone = CalendarTimeZones.Resolve(start.TimeZoneId);
            return CalendarDateValue.FromZonedInstant(utc, start.TimeZoneId!, zone);
        }
        if (start.Kind == CalendarDateValueKind.Utc) return CalendarDateValue.FromUtc(utc);
        var local = TimeZoneInfo.ConvertTime(utc, LocalZone).DateTime;
        return CalendarDateValue.FromFloating(local);
    }

    private static CalendarDateValue ParseUntil(string value, CalendarDateValue start)
    {
        value = value.Trim();
        if (value.Length == 8 && DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)) return CalendarDateValue.FromDate(date);
        if (value.EndsWith('Z') && DateTimeOffset.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utc)) return CalendarDateValue.FromUtc(utc);
        if (start.Kind == CalendarDateValueKind.Zoned &&
            DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local))
        {
            var zone = CalendarTimeZones.Resolve(start.TimeZoneId);
            return CalendarDateValue.FromTimeZone(local, start.TimeZoneId!, zone);
        }
        if (DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var floating)) return CalendarDateValue.FromFloating(floating);
        throw new CalDavValidationException("UNTIL enthält einen ungültigen Wert.");
    }

    private static CalendarDateValue ParseDateValue(CalDavService.ContentLine property)
    {
        var raw = property.Value.Trim();
        var valueType = property.Parameter("VALUE");
        if (valueType is not null && !valueType.Equals("DATE", StringComparison.OrdinalIgnoreCase) &&
            !valueType.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase))
        {
            throw new CalDavValidationException($"VALUE={valueType} wird bei {property.Name} nicht unterstützt.");
        }
        var dateOnly = valueType?.Equals("DATE", StringComparison.OrdinalIgnoreCase) == true ||
                       valueType is null && raw.Length == 8;
        if (dateOnly)
        {
            if (valueType?.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase) == true || raw.Length != 8 ||
                !DateOnly.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                throw new CalDavValidationException($"Ungültiges Datum in {property.Name}.");
            }
            return CalendarDateValue.FromDate(date);
        }

        var utc = raw.EndsWith('Z');
        var dateTimeText = utc ? raw[..^1] : raw;
        if (!DateTime.TryParseExact(dateTimeText, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local))
        {
            throw new CalDavValidationException($"Ungültiger Zeitpunkt in {property.Name}.");
        }
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var timeZoneId = property.Parameter("TZID");
        if (utc)
        {
            if (!string.IsNullOrEmpty(timeZoneId)) throw new CalDavValidationException("UTC besitzt kein TZID.");
            return CalendarDateValue.FromUtc(new DateTimeOffset(local, TimeSpan.Zero));
        }
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try
            {
                var zone = CalendarTimeZones.Resolve(timeZoneId);
                return CalendarDateValue.FromTimeZone(local, timeZoneId, zone);
            }
            catch (ArgumentException exception)
            {
                throw new CalDavValidationException($"TZID '{timeZoneId}' ist nicht verfügbar.", exception);
            }
        }
        if (timeZoneId is not null) throw new CalDavValidationException("TZID darf nicht leer sein.");
        return CalendarDateValue.FromFloating(local);
    }

    private static CalendarDateValue AddDuration(CalendarDateValue start, TimeSpan duration)
    {
        try
        {
            if (start.IsAllDay)
            {
                if (duration.Ticks % TimeSpan.TicksPerDay != 0)
                    throw new CalDavValidationException("Ganztägige DURATION muss ganze Tage enthalten.");
                return CalendarDateValue.FromDate(start.Date.AddDays(duration.Days));
            }
            if (start.Kind == CalendarDateValueKind.Zoned)
            {
                var zone = CalendarTimeZones.Resolve(start.TimeZoneId);
                return CalendarDateValue.FromZonedInstant(start.Value + duration, start.TimeZoneId!, zone);
            }
            if (start.Kind == CalendarDateValueKind.Utc)
                return CalendarDateValue.FromUtc(start.Value + duration);
            return start.WithLocalDateTime(start.LocalDateTime + duration);
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException)
        {
            throw new CalDavValidationException("DURATION überschreitet den Datumsbereich.", exception);
        }
    }

    /// <summary>
    /// Verschiebt EXDATE und RECURRENCE-ID mit, wenn sich der Beginn der
    /// wiederkehrenden Reihe ändert. Die Wandzeit bleibt dabei erhalten.
    /// </summary>
    private static void ShiftExceptions(CalDavService.Document document, CalDavService.Component master,
        CalendarDateValue oldStart, CalendarDateValue newStart)
    {
        var delta = newStart.LocalDateTime - oldStart.LocalDateTime;
        var oldZone = ZoneFor(oldStart);
        var newZone = ZoneFor(newStart);

        foreach (var property in master.Properties.Where(property =>
                     property.Name.Equals("EXDATE", StringComparison.OrdinalIgnoreCase) ||
                     property.Name.Equals("RDATE", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var rawValues = property.Value.Split(',', StringSplitOptions.None);
            var values = new List<CalendarDateValue>(rawValues.Length);
            var shifted = new List<CalendarDateValue>(rawValues.Length);
            var canShift = rawValues.Length > 0;
            foreach (var raw in rawValues)
            {
                try
                {
                    var value = ParseDateValue(property.WithValue(raw.Trim()));
                    if (value.IsAllDay != oldStart.IsAllDay)
                    {
                        canShift = false;
                        break;
                    }
                    values.Add(value);
                    shifted.Add(ShiftDateValue(value, oldStart, newStart, delta, oldZone, newZone));
                }
                catch (Exception exception) when (exception is CalDavValidationException or ArgumentException
                                                     or OverflowException)
                {
                    canShift = false;
                    break;
                }
            }

            // Bei einem unbekannten oder gemischten Werttyp lassen wir die
            // ursprüngliche Eigenschaft unverändert, statt fremde Daten zu verlieren.
            if (!canShift || values.Count != rawValues.Length) continue;
            var index = master.Properties.IndexOf(property);
            master.Properties.RemoveAt(index);
            foreach (var value in shifted)
            {
                master.Properties.Insert(index++, DateProperty(property.Name, value));
            }
        }

        var overrides = document.Root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase) &&
            Optional(component, "RECURRENCE-ID") is not null).ToList();
        foreach (var component in overrides)
        {
            try
            {
                var recurrence = ParseDateValue(Required(component, "RECURRENCE-ID"));
                if (recurrence.IsAllDay != oldStart.IsAllDay) continue;
                var shifted = ShiftDateValue(recurrence, oldStart, newStart, delta, oldZone, newZone);
                SetDate(component, "RECURRENCE-ID", shifted);
            }
            catch (Exception exception) when (exception is CalDavValidationException or ArgumentException
                                                 or OverflowException)
            {
                // Eine defekte Ausnahme bleibt für die manuelle Reparatur erhalten.
            }
        }
    }

    private static TimeZoneInfo ZoneFor(CalendarDateValue value) => value.Kind switch
    {
        CalendarDateValueKind.Zoned => CalendarTimeZones.Resolve(value.TimeZoneId),
        CalendarDateValueKind.Utc => TimeZoneInfo.Utc,
        _ => LocalZone,
    };

    private static CalendarDateValue ShiftDateValue(CalendarDateValue value, CalendarDateValue oldStart,
        CalendarDateValue newStart, TimeSpan delta, TimeZoneInfo oldZone, TimeZoneInfo newZone)
    {
        if (value.IsAllDay)
        {
            return CalendarDateValue.FromDate(DateOnly.FromDateTime(value.Date.ToDateTime(TimeOnly.MinValue) + delta));
        }

        var valueZone = value.Kind == CalendarDateValueKind.Floating ? LocalZone : newZone;
        var instant = value.ToUniversalTime(valueZone);
        var wall = TimeZoneInfo.ConvertTime(instant, oldZone).DateTime + delta;
        if (newStart.Kind == CalendarDateValueKind.Utc)
        {
            return CalendarDateValue.FromUtc(new DateTimeOffset(wall, TimeSpan.Zero));
        }
        if (newStart.Kind == CalendarDateValueKind.Zoned)
        {
            return CalendarDateValue.FromTimeZone(wall, newStart.TimeZoneId!, newZone);
        }
        return CalendarDateValue.FromFloating(wall);
    }

    /// <summary>
    /// Entfernt einzelne Overrides, die nach einer neuen Regel oder einem
    /// neuen Beginn nicht mehr zur Recurrence-Set des Masters gehören.
    /// </summary>
    private static void DropStaleOverrides(CalDavService.Document document)
    {
        var events = document.Root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
        var master = events.FirstOrDefault(component => Optional(component, "RECURRENCE-ID") is null);
        var overrides = events.Where(component => Optional(component, "RECURRENCE-ID") is not null).ToList();
        if (master is null || overrides.Count == 0) return;

        CalendarEventDetails details;
        try
        {
            details = ReadMaster(document, master);
        }
        catch (Exception exception) when (exception is CalDavValidationException or ArgumentException)
        {
            return;
        }

        var zone = LocalZone;
        DateTimeOffset? last = null;
        foreach (var component in overrides)
        {
            try
            {
                var recurrence = ParseDateValue(Required(component, "RECURRENCE-ID"));
                var instant = recurrence.ToUniversalTime(zone);
                if (last is null || instant > last.Value) last = instant;
            }
            catch (Exception exception) when (exception is CalDavValidationException or ArgumentException
                                                 or OverflowException)
            {
                // Ungültige Overrides werden unten entfernt.
            }
        }

        HashSet<string>? valid = null;
        if (last is not null)
        {
            if (details.AllDay)
            {
                var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(last.Value, zone).DateTime);
                if (lastDay >= details.Start.Date && lastDay < DateOnly.MaxValue)
                {
                    valid = ExpandMasterKeys(document, master, details,
                        details.Start.Date, lastDay.AddDays(1), zone);
                }
                else
                {
                    valid = new HashSet<string>(StringComparer.Ordinal);
                }
            }
            else
            {
                var start = details.Start.ToUniversalTime(zone);
                if (last.Value >= start && last.Value < DateTimeOffset.MaxValue)
                {
                    valid = ExpandMasterKeys(document, master, details,
                        start, last.Value.AddSeconds(1), zone);
                }
                else
                {
                    valid = new HashSet<string>(StringComparer.Ordinal);
                }
            }
        }

        // Ein nicht auswertbarer Master darf nicht zu Datenverlust führen.
        if (valid is null && last is not null) return;
        valid ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in overrides)
        {
            try
            {
                var recurrence = ParseDateValue(Required(component, "RECURRENCE-ID"));
                if (!valid.Contains(OccurrenceKey(recurrence, zone)))
                {
                    document.Root.Children.Remove(component);
                }
            }
            catch (Exception exception) when (exception is CalDavValidationException or ArgumentException
                                                 or OverflowException)
            {
                document.Root.Children.Remove(component);
            }
        }
    }

    private static HashSet<string>? ExpandMasterKeys(CalDavService.Document document,
        CalDavService.Component master, CalendarEventDetails details,
        DateOnly allDayStart, DateOnly allDayEnd, TimeZoneInfo zone) =>
        ExpandMasterKeysCore(document, master, details, allDayStart, allDayEnd, null, null, zone);

    private static HashSet<string>? ExpandMasterKeys(CalDavService.Document document,
        CalDavService.Component master, CalendarEventDetails details,
        DateTimeOffset timedStart, DateTimeOffset timedEnd, TimeZoneInfo zone) =>
        ExpandMasterKeysCore(document, master, details, null, null, timedStart, timedEnd, zone);

    private static HashSet<string>? ExpandMasterKeysCore(CalDavService.Document document,
        CalDavService.Component master, CalendarEventDetails details,
        DateOnly? allDayStart, DateOnly? allDayEnd,
        DateTimeOffset? timedStart, DateTimeOffset? timedEnd, TimeZoneInfo zone)
    {
        try
        {
            // Für die Prüfung der Recurrence-Set zählt ein stornierter Master
            // wie in der Go-Referenz weiterhin als Ausgangspunkt.
            var masterCopy = CloneComponent(master);
            Remove(masterCopy, "STATUS");
            var root = new CalDavService.Component("VCALENDAR");
            foreach (var property in document.Root.Properties) root.Properties.Add(property);
            root.Children.Add(masterCopy);
            var temporary = new CalendarEvent
            {
                Uid = Optional(master, "UID")?.TextValue() ?? "recurrence-check",
                ICal = CalDavService.WriteDocument(new CalDavService.Document(root)),
            };

            var keys = new HashSet<string>(StringComparer.Ordinal);
            var occurrences = details.AllDay
                ? Expand(temporary, allDayStart!.Value, allDayEnd!.Value, zone)
                : Expand(temporary, timedStart!.Value, timedEnd!.Value, zone);
            foreach (var occurrence in occurrences) keys.Add(occurrence.Key);
            return keys;
        }
        catch (Exception exception) when (exception is CalDavValidationException or CalendarRecurrenceException
                                             or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static CalDavService.Component CloneComponent(CalDavService.Component source)
    {
        var clone = new CalDavService.Component(source.Name);
        clone.Properties.AddRange(source.Properties);
        foreach (var child in source.Children) clone.Children.Add(CloneComponent(child));
        return clone;
    }

    private static void UpdateRecurrence(CalDavService.Document document, CalDavService.Component master,
        CalendarEventDetails old, EventInput input, CalendarDateValue start)
    {
        var repeat = input.Repeat?.Trim().ToLowerInvariant() ?? "never";
        if (repeat is not ("never" or "daily" or "weekly" or "biweekly" or "monthly" or "yearly" or "custom"))
        {
            throw new CalDavValidationException("Unbekannte Wiederholung.");
        }
        if (repeat == "custom" && string.IsNullOrWhiteSpace(input.RecurrenceRule) && old.Recurrence != "custom")
        {
            throw new CalDavValidationException("Für eine individuelle Wiederholung fehlt die RRULE.");
        }

        if (repeat == "never")
        {
            Remove(master, "RRULE");
            Remove(master, "RDATE");
            Remove(master, "EXDATE");
            foreach (var component in document.Root.Children.Where(component =>
                         component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase) &&
                         Optional(component, "RECURRENCE-ID") is not null).ToList())
            {
                document.Root.Children.Remove(component);
            }
            return;
        }
        if (repeat == "custom") return; // Eine fremde Regel bleibt bytegenau erhalten.

        var rule = repeat switch
        {
            "daily" => "FREQ=DAILY",
            "weekly" => "FREQ=WEEKLY",
            "biweekly" => "FREQ=WEEKLY;INTERVAL=2",
            "monthly" => "FREQ=MONTHLY",
            "yearly" => "FREQ=YEARLY",
            _ => throw new CalDavValidationException("Unbekannte Wiederholung."),
        };
        if (input.Until is { } until)
        {
            if (until.Date < start.LocalDateTime.Date) throw new CalDavValidationException("Die Wiederholung endet vor dem ersten Termin.");
            rule += start.IsAllDay
                ? $";UNTIL={until:yyyyMMdd}"
                : $";UNTIL={(until.Date.AddDays(1).AddSeconds(-1)).ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}";
        }
        SetProperty(master, "RRULE", $"RRULE:{rule}", "RRULE", [], rule);
    }

    private static void SetText(CalDavService.Component component, string name, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Remove(component, name);
            return;
        }
        var escaped = CalDavService.EscapeText(value.Replace("\r\n", "\n", StringComparison.Ordinal));
        var property = Property(name, escaped, []);
        SetProperty(component, name, property.Raw, property.Name, property.Parameters, property.Value);
    }

    private static void SetDate(CalDavService.Component component, string name, CalendarDateValue value)
    {
        var property = DateProperty(name, value);
        SetProperty(component, name, property.Raw, property.Name, property.Parameters, property.Value);
    }

    internal static CalDavService.ContentLine DateProperty(string name, CalendarDateValue value)
    {
        if (value.IsAllDay)
        {
            var rawValue = value.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return Property(name, rawValue, [new CalDavService.Parameter("VALUE", "DATE")]);
        }
        if (value.Kind == CalendarDateValueKind.Utc)
        {
            var rawValue = value.Value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            return Property(name, rawValue, []);
        }
        if (value.Kind == CalendarDateValueKind.Zoned)
        {
            var rawValue = value.LocalDateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            return Property(name, rawValue, [new CalDavService.Parameter("TZID", value.TimeZoneId!)]);
        }
        return Property(name, value.LocalDateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture), []);
    }

    internal static CalDavService.ContentLine Property(string name, string value,
        IReadOnlyList<CalDavService.Parameter> parameters)
    {
        var left = new StringBuilder(name);
        foreach (var parameter in parameters)
        {
            var parameterValue = parameter.Value;
            if (parameterValue.Any(character => character is ';' or ':' or ',' or '"' || char.IsWhiteSpace(character)))
            {
                parameterValue = $"\"{parameterValue.Replace("\"", "\\\"")}\"";
            }
            left.Append(';').Append(parameter.Name).Append('=').Append(parameterValue);
        }
        var raw = $"{left}:{value}";
        return new CalDavService.ContentLine(raw, name, value, parameters, $"{left}:");
    }

    private static void SetProperty(CalDavService.Component component, string name, string raw,
        string propertyName, IReadOnlyList<CalDavService.Parameter> parameters, string? value = null)
    {
        var indices = component.Properties.Select((property, index) => (property, index))
            .Where(item => item.property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.index).ToList();
        var line = new CalDavService.ContentLine(raw, propertyName, value ?? raw[(raw.IndexOf(':') + 1)..], parameters);
        if (indices.Count == 0)
        {
            component.Properties.Add(line);
            return;
        }
        var first = indices[0];
        foreach (var index in indices.AsEnumerable().Reverse()) component.Properties.RemoveAt(index);
        component.Properties.Insert(first, line);
    }

    private static void Remove(CalDavService.Component component, string name) =>
        component.Properties.RemoveAll(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static void Touch(CalDavService.Component master)
    {
        var now = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        SetProperty(master, "DTSTAMP", $"DTSTAMP:{now}", "DTSTAMP", []);
        SetProperty(master, "LAST-MODIFIED", $"LAST-MODIFIED:{now}", "LAST-MODIFIED", []);
        var sequence = 0;
        if (int.TryParse(Optional(master, "SEQUENCE")?.Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var current) && current >= 0) sequence = current;
        sequence++;
        SetProperty(master, "SEQUENCE", $"SEQUENCE:{sequence}", "SEQUENCE", []);
    }

    private static CalDavService.ContentLine? Optional(CalDavService.Component component, string name) =>
        component.Properties.LastOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static CalDavService.ContentLine Required(CalDavService.Component component, string name) =>
        Optional(component, name) ?? throw new CalDavValidationException($"{name} fehlt in {component.Name}.");
}
