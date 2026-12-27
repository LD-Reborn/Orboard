using System.Collections.ObjectModel;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Zentrale, hart begrenzte Ressourcenlimits für Kalenderoperationen.</summary>
public static class CalendarLimits
{
    public const int MaxICalendarBytes = 20 * 1024 * 1024;
    public const int MaxRecurrenceExpansionSteps = 40_000;
    public const int MaxImportedEvents = 10_000;
    public const int MaxImportedExcludedDates = 40_000;
    public const int MaxComponentDepth = 32;
    public const int MaxPropertiesPerComponent = 10_000;
}

/// <summary>Ein ungültiges oder nicht sicher importierbares iCalendar-Dokument.</summary>
public sealed class CalendarImportException : Exception
{
    public CalendarImportException(string message) : base(message)
    {
    }

    public CalendarImportException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Eine ungültige RRULE oder ein Überschreiten des Expansion-Limits.</summary>
public sealed class CalendarRecurrenceException : Exception
{
    public CalendarRecurrenceException(string message) : base(message)
    {
    }

    public CalendarRecurrenceException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public enum CalendarDateValueKind
{
    /// <summary>Ein ganztägiger Wert ohne Zeit und Zeitzone.</summary>
    Date,
    /// <summary>Eine lokale Wandzeit ohne Zeitzone.</summary>
    Floating,
    /// <summary>Ein UTC-Zeitpunkt.</summary>
    Utc,
    /// <summary>Eine lokale Wandzeit mit einer benannten Zeitzone.</summary>
    Zoned,
}

/// <summary>
/// Ein iCalendar-Datum bzw. eine iCalendar-Datum-Uhrzeit. Bei <see cref="Zoned"/>
/// bleibt die Zeitzone erhalten, damit Wiederholungen auch über Sommerzeitwechsel
/// die lokale Wandzeit beibehalten.
/// </summary>
public readonly record struct CalendarDateValue
{
    private CalendarDateValue(CalendarDateValueKind kind, DateTimeOffset value, string? timeZoneId)
    {
        Kind = kind;
        Value = value;
        TimeZoneId = timeZoneId;
    }

    public CalendarDateValueKind Kind { get; }

    /// <summary>
    /// Der gespeicherte Zeitpunkt. Bei Date und Floating ist der Offset null;
    /// bei Zoned entspricht er dem Offset des gespeicherten Wandzeitpunkts.
    /// </summary>
    public DateTimeOffset Value { get; }

    public string? TimeZoneId { get; }

    public bool IsAllDay => Kind == CalendarDateValueKind.Date;

    /// <summary>Das Datum in der jeweiligen Kalender- bzw. Wandzeit.</summary>
    public DateOnly Date => DateOnly.FromDateTime(LocalDateTime);

    /// <summary>Die Wandzeit beziehungsweise die UTC-Wandzeit.</summary>
    public DateTime LocalDateTime
    {
        get
        {
            if (Kind is CalendarDateValueKind.Date or CalendarDateValueKind.Floating)
            {
                return Value.DateTime;
            }

            if (Kind == CalendarDateValueKind.Utc)
            {
                return Value.UtcDateTime;
            }

            var timeZone = CalendarTimeZones.Resolve(TimeZoneId);
            return TimeZoneInfo.ConvertTime(Value, timeZone).DateTime;
        }
    }

    public static CalendarDateValue FromDate(DateOnly date) =>
        new(CalendarDateValueKind.Date,
            new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), null);

    public static CalendarDateValue FromFloating(DateTime localDateTime)
    {
        localDateTime = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        return new(CalendarDateValueKind.Floating,
            new DateTimeOffset(localDateTime, TimeSpan.Zero), null);
    }

    public static CalendarDateValue FromUtc(DateTimeOffset value) =>
        new(CalendarDateValueKind.Utc, value.ToUniversalTime(), "UTC");

    public static CalendarDateValue FromTimeZone(
        DateTime localDateTime, string timeZoneId, TimeZoneInfo timeZone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        ArgumentNullException.ThrowIfNull(timeZone);
        localDateTime = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(localDateTime))
        {
            throw new ArgumentException("Die lokale Zeit liegt in einer Sommerzeit-Lücke.", nameof(localDateTime));
        }

        // Bei einer mehrdeutigen Wandzeit wird deterministisch der frühere
        // UTC-Zeitpunkt (der größte Offset) gewählt.
        var offset = CalendarTimeZones.GetOffset(timeZone, localDateTime);
        return new CalendarDateValue(CalendarDateValueKind.Zoned,
            new DateTimeOffset(localDateTime, offset), timeZoneId);
    }

    /// <summary>
    /// Wandelt den Wert in einen DateTimeOffset um. Floating-Werte verwenden
    /// standardmäßig UTC; für eine lokale Kalenderansicht ist eine Zeitzone zu übergeben.
    /// </summary>
    public DateTimeOffset ToDateTimeOffset(TimeZoneInfo? floatingTimeZone = null)
    {
        if (Kind is CalendarDateValueKind.Utc or CalendarDateValueKind.Zoned)
        {
            return Value;
        }

        var timeZone = floatingTimeZone ?? TimeZoneInfo.Utc;
        var local = Value.DateTime;
        var offset = timeZone.IsInvalidTime(local)
            ? throw new ArgumentException("Die lokale Zeit liegt in einer Sommerzeit-Lücke.", nameof(floatingTimeZone))
            : CalendarTimeZones.GetOffset(timeZone, local);
        return new DateTimeOffset(local, offset);
    }

    public DateTimeOffset ToUniversalTime(TimeZoneInfo? floatingTimeZone = null) =>
        ToDateTimeOffset(floatingTimeZone).ToUniversalTime();

    /// <summary>Erzeugt denselben Werttyp mit einer anderen Wandzeit.</summary>
    public CalendarDateValue WithLocalDateTime(DateTime localDateTime)
    {
        localDateTime = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        return Kind switch
        {
            CalendarDateValueKind.Date => FromDate(DateOnly.FromDateTime(localDateTime)),
            CalendarDateValueKind.Floating => FromFloating(localDateTime),
            CalendarDateValueKind.Utc => FromUtc(new DateTimeOffset(localDateTime, TimeSpan.Zero)),
            CalendarDateValueKind.Zoned => FromTimeZone(
                localDateTime, TimeZoneId!, CalendarTimeZones.Resolve(TimeZoneId)),
            _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
        };
    }

    internal static CalendarDateValue FromZonedInstant(
        DateTimeOffset instant, string timeZoneId, TimeZoneInfo timeZone)
    {
        var offset = timeZone.GetUtcOffset(instant);
        return new CalendarDateValue(CalendarDateValueKind.Zoned, instant.ToOffset(offset), timeZoneId);
    }

    internal static bool TryFromTimeZone(
        DateTime localDateTime, string timeZoneId, TimeZoneInfo timeZone, out CalendarDateValue value)
    {
        localDateTime = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(localDateTime))
        {
            value = default;
            return false;
        }

        value = FromTimeZone(localDateTime, timeZoneId, timeZone);
        return true;
    }
}

/// <summary>Eine vollständige, nach UID gruppierte iCalendar-Ressource.</summary>
public sealed record CalendarImportResource(string Uid, string ICal);

/// <summary>Importierte Ressourcen und die Anzahl übersprungener Komponenten/Gruppen.</summary>
public sealed record CalendarImportResult(IReadOnlyList<CalendarImportResource> Resources, int Skipped);

/// <summary>Ein importierter VEVENT ohne Abhängigkeit vom YesSql-Modell.</summary>
public sealed class CalendarEventDefinition
{
    public CalendarEventDefinition(
        string uid,
        CalendarDateValue start,
        CalendarDateValue? end,
        string summary,
        string? location,
        string? description,
        string? recurrenceRule,
        IEnumerable<CalendarDateValue>? excludedDates)
    {
        if (string.IsNullOrWhiteSpace(uid)) throw new ArgumentException("UID fehlt.", nameof(uid));
        Uid = uid;
        Start = start;
        Summary = summary ?? string.Empty;
        Location = location;
        Description = description;
        RecurrenceRule = string.IsNullOrWhiteSpace(recurrenceRule) ? null : recurrenceRule.Trim();
        ExcludedDates = new ReadOnlyCollection<CalendarDateValue>(
            (excludedDates ?? Enumerable.Empty<CalendarDateValue>()).ToList());

        var hasExplicitEnd = end is not null;
        if (start.IsAllDay)
        {
            End = end ?? CalendarDateValue.FromDate(start.Date.AddDays(1));
            if (!End.IsAllDay) throw new ArgumentException("DTEND muss ganztägig sein.", nameof(end));
            if (End.Date <= start.Date) throw new ArgumentException("Ganztägiges DTEND muss exklusive und nach DTSTART liegen.", nameof(end));
        }
        else
        {
            End = end ?? start;
            if (End.IsAllDay) throw new ArgumentException("DTEND muss eine Datum-Uhrzeit sein.", nameof(end));
            if ((start.Kind == CalendarDateValueKind.Floating || End.Kind == CalendarDateValueKind.Floating) &&
                start.Kind != End.Kind)
            {
                throw new ArgumentException("Floating- und Zeitzonen-Werte dürfen nicht gemischt werden.", nameof(end));
            }

            if (hasExplicitEnd && End.ToUniversalTime() <= start.ToUniversalTime())
            {
                throw new ArgumentException("Explizites DTEND muss nach DTSTART liegen.", nameof(end));
            }
        }
    }

    public string Uid { get; }
    public CalendarDateValue Start { get; }
    public CalendarDateValue End { get; }
    public string Summary { get; }
    public string? Location { get; }
    public string? Description { get; }
    public string? RecurrenceRule { get; }
    public IReadOnlyList<CalendarDateValue> ExcludedDates { get; }

    public bool IsAllDay => Start.IsAllDay;
    public DateOnly? StartDate => IsAllDay ? Start.Date : null;
    public DateOnly? EndDateExclusive => IsAllDay ? End.Date : null;
    public DateTimeOffset? StartsAt => IsAllDay ? null : Start.ToDateTimeOffset();
    public DateTimeOffset? EndsAt => IsAllDay ? null : End.ToDateTimeOffset();

    internal TimeSpan TimedDuration => End.Value - Start.Value;
    internal int AllDayDurationDays => End.Date.DayNumber - Start.Date.DayNumber;
}

/// <summary>Eine expandierte Termininstanz.</summary>
public sealed record CalendarOccurrence(
    CalendarEventDefinition Event,
    CalendarDateValue Start,
    CalendarDateValue End)
{
    public bool IsAllDay => Start.IsAllDay;
    public DateOnly? StartDate => IsAllDay ? Start.Date : null;
    public DateOnly? EndDateExclusive => IsAllDay ? End.Date : null;
    public DateTimeOffset? StartsAt => IsAllDay ? null : Start.ToDateTimeOffset();
    public DateTimeOffset? EndsAt => IsAllDay ? null : End.ToDateTimeOffset();
}

internal static class CalendarTimeZones
{
    public static TimeZoneInfo Resolve(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId)) throw new ArgumentException("TZID fehlt.", nameof(timeZoneId));
        if (timeZoneId.Equals("UTC", StringComparison.OrdinalIgnoreCase) ||
            timeZoneId.Equals("GMT", StringComparison.OrdinalIgnoreCase) ||
            timeZoneId.Equals("Etc/UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var timeZone))
        {
            return timeZone;
        }

        // Windows-Zeitzonen-IDs werden auf .NET 6+ automatisch übersetzt.
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZoneId, out var ianaId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out timeZone))
        {
            return timeZone;
        }

        throw new ArgumentException($"Die Zeitzone '{timeZoneId}' ist nicht verfügbar.", nameof(timeZoneId));
    }

    public static TimeSpan GetOffset(TimeZoneInfo timeZone, DateTime localDateTime)
    {
        if (!timeZone.IsAmbiguousTime(localDateTime))
        {
            return timeZone.GetUtcOffset(localDateTime);
        }

        return timeZone.GetAmbiguousTimeOffsets(localDateTime).Max();
    }
}
