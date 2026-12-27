using System.Collections.ObjectModel;
using System.Globalization;

namespace Orboard.Modules.HomeCloud.Services;

public enum CalendarRecurrenceFrequency
{
    Daily,
    Weekly,
    Monthly,
    Yearly,
}

public readonly record struct CalendarRecurrenceWeekday(int Ordinal, DayOfWeek DayOfWeek);

/// <summary>
/// Parse eine unterstützte RFC-5545-RRULE. Nicht unterstützte RRULE-Bausteine
/// werden ausdrücklich abgelehnt, statt stillschweigend falsch expandiert zu werden.
/// </summary>
public sealed class CalendarRecurrenceRule
{
    private CalendarRecurrenceRule(
        string value,
        CalendarRecurrenceFrequency frequency,
        int interval,
        int? count,
        CalendarDateValue? until,
        IReadOnlyList<CalendarRecurrenceWeekday> byDay,
        IReadOnlyList<int> byMonthDay,
        IReadOnlyList<int> byMonth,
        IReadOnlyList<int> bySetPosition,
        DayOfWeek weekStart)
    {
        Value = value;
        Frequency = frequency;
        Interval = interval;
        Count = count;
        Until = until;
        ByDay = byDay;
        ByMonthDay = byMonthDay;
        ByMonth = byMonth;
        BySetPosition = bySetPosition;
        WeekStart = weekStart;
    }

    public string Value { get; }
    public CalendarRecurrenceFrequency Frequency { get; }
    public int Interval { get; }
    public int? Count { get; }
    public CalendarDateValue? Until { get; }
    public IReadOnlyList<CalendarRecurrenceWeekday> ByDay { get; }
    public IReadOnlyList<int> ByMonthDay { get; }
    public IReadOnlyList<int> ByMonth { get; }
    public IReadOnlyList<int> BySetPosition { get; }
    public DayOfWeek WeekStart { get; }

    public static CalendarRecurrenceRule Parse(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule))
        {
            throw new CalendarRecurrenceException("Die RRULE ist leer.");
        }

        var value = rule.Trim();
        if (value.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) value = value[6..];
        if (value.Length == 0) throw new CalendarRecurrenceException("Die RRULE ist leer.");

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in value.Split(';', StringSplitOptions.None))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || equals == part.Length - 1)
            {
                throw new CalendarRecurrenceException($"Ungültiger RRULE-Baustein '{part}'.");
            }

            var key = part[..equals].Trim().ToUpperInvariant();
            var partValue = part[(equals + 1)..].Trim();
            if (!parts.TryAdd(key, partValue))
            {
                throw new CalendarRecurrenceException($"Der RRULE-Schlüssel '{key}' ist doppelt.");
            }
        }

        if (!parts.TryGetValue("FREQ", out var frequencyValue))
        {
            throw new CalendarRecurrenceException("FREQ fehlt in der RRULE.");
        }

        var frequency = frequencyValue.ToUpperInvariant() switch
        {
            "DAILY" => CalendarRecurrenceFrequency.Daily,
            "WEEKLY" => CalendarRecurrenceFrequency.Weekly,
            "MONTHLY" => CalendarRecurrenceFrequency.Monthly,
            "YEARLY" => CalendarRecurrenceFrequency.Yearly,
            _ => throw new CalendarRecurrenceException($"FREQUENZ '{frequencyValue}' wird nicht unterstützt."),
        };

        var interval = ParsePositiveInt(parts, "INTERVAL", 1);
        var count = parts.TryGetValue("COUNT", out var countValue)
            ? ParsePositiveInt(countValue, "COUNT")
            : (int?)null;
        var until = parts.TryGetValue("UNTIL", out var untilValue)
            ? ParseUntil(untilValue)
            : (CalendarDateValue?)null;
        if (count is not null && until is not null)
        {
            throw new CalendarRecurrenceException("COUNT und UNTIL dürfen nicht gemeinsam auftreten.");
        }

        var byDay = parts.TryGetValue("BYDAY", out var byDayValue)
            ? ParseByDay(byDayValue)
            : Array.Empty<CalendarRecurrenceWeekday>();
        var byMonthDay = parts.TryGetValue("BYMONTHDAY", out var byMonthDayValue)
            ? ParseIntegerList(byMonthDayValue, "BYMONTHDAY", -31, 31, 0, 31)
            : Array.Empty<int>();
        var byMonth = parts.TryGetValue("BYMONTH", out var byMonthValue)
            ? ParseIntegerList(byMonthValue, "BYMONTH", 1, 12, null, 12)
            : Array.Empty<int>();
        var bySetPosition = parts.TryGetValue("BYSETPOS", out var bySetPositionValue)
            ? ParseIntegerList(bySetPositionValue, "BYSETPOS", -366, 366, 0, 366)
            : Array.Empty<int>();
        var weekStart = parts.TryGetValue("WKST", out var weekStartValue)
            ? ParseWeekday(weekStartValue).DayOfWeek
            : DayOfWeek.Monday;

        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FREQ", "INTERVAL", "COUNT", "UNTIL", "BYDAY", "BYMONTHDAY", "BYMONTH", "BYSETPOS", "WKST",
        };
        var unknown = parts.Keys.FirstOrDefault(key => !supported.Contains(key));
        if (unknown is not null)
        {
            throw new CalendarRecurrenceException($"RRULE-Baustein '{unknown}' wird nicht unterstützt.");
        }

        return new CalendarRecurrenceRule(
            value,
            frequency,
            interval,
            count,
            until,
            ReadOnly(byDay),
            ReadOnly(byMonthDay),
            ReadOnly(byMonth),
            ReadOnly(bySetPosition),
            weekStart);
    }

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> values) =>
        new ReadOnlyCollection<T>(values.ToList());

    private static int ParsePositiveInt(IReadOnlyDictionary<string, string> parts, string key, int defaultValue)
    {
        if (!parts.TryGetValue(key, out var value)) return defaultValue;
        return ParsePositiveInt(value, key);
    }

    private static int ParsePositiveInt(string value, string key)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0)
        {
            throw new CalendarRecurrenceException($"{key} muss eine positive ganze Zahl sein.");
        }

        return result;
    }

    private static IReadOnlyList<int> ParseIntegerList(
        string value, string key, int minimum, int maximum, int? forbidden, int maxCount)
    {
        var values = new List<int>();
        foreach (var item in value.Split(',', StringSplitOptions.None))
        {
            if (!int.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ||
                number < minimum || number > maximum || number == forbidden)
            {
                throw new CalendarRecurrenceException($"Ungültiger Wert '{item}' in {key}.");
            }

            if (!values.Contains(number)) values.Add(number);
            if (values.Count > maxCount)
            {
                throw new CalendarRecurrenceException($"{key} enthält zu viele Werte.");
            }
        }

        if (values.Count == 0) throw new CalendarRecurrenceException($"{key} ist leer.");
        return ReadOnly(values);
    }

    private static IReadOnlyList<CalendarRecurrenceWeekday> ParseByDay(string value)
    {
        var result = new List<CalendarRecurrenceWeekday>();
        foreach (var item in value.Split(',', StringSplitOptions.None))
        {
            var weekday = ParseWeekday(item);
            if (result.Any(existing => existing == weekday))
            {
                throw new CalendarRecurrenceException($"Doppelter BYDAY-Wert '{item}'.");
            }

            result.Add(weekday);
            if (result.Count > 100) throw new CalendarRecurrenceException("BYDAY enthält zu viele Werte.");
        }

        if (result.Count == 0) throw new CalendarRecurrenceException("BYDAY ist leer.");
        return ReadOnly(result);
    }

    private static CalendarRecurrenceWeekday ParseWeekday(string value)
    {
        if (value.Length < 2) throw new CalendarRecurrenceException($"Ungültiger Wochentag '{value}'.");
        var dayName = value[^2..].ToUpperInvariant();
        var day = dayName switch
        {
            "MO" => DayOfWeek.Monday,
            "TU" => DayOfWeek.Tuesday,
            "WE" => DayOfWeek.Wednesday,
            "TH" => DayOfWeek.Thursday,
            "FR" => DayOfWeek.Friday,
            "SA" => DayOfWeek.Saturday,
            "SU" => DayOfWeek.Sunday,
            _ => throw new CalendarRecurrenceException($"Unbekannter Wochentag '{value}'."),
        };

        var ordinal = 0;
        if (value.Length > 2)
        {
            var ordinalText = value[..^2];
            if (!int.TryParse(ordinalText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ordinal) ||
                ordinal is < -53 or > 53 or 0)
            {
                throw new CalendarRecurrenceException($"Ungültiger BYDAY-Ordinale '{value}'.");
            }
        }

        return new CalendarRecurrenceWeekday(ordinal, day);
    }

    private static CalendarDateValue ParseUntil(string value)
    {
        value = value.Trim();
        try
        {
            if (value.Length == 8 && value.All(char.IsDigit))
            {
                if (DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date)) return CalendarDateValue.FromDate(date);
            }
            else
            {
                var isUtc = value.EndsWith("Z", StringComparison.Ordinal);
                var dateTimeValue = isUtc ? value[..^1] : value;
                if (DateTime.TryParseExact(dateTimeValue, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var local))
                {
                    local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
                    return isUtc
                        ? CalendarDateValue.FromUtc(new DateTimeOffset(local, TimeSpan.Zero))
                        : CalendarDateValue.FromFloating(local);
                }
            }
        }
        catch (ArgumentException exception)
        {
            throw new CalendarRecurrenceException("UNTIL ist ungültig.", exception);
        }

        throw new CalendarRecurrenceException($"UNTIL '{value}' ist kein gültiges iCalendar-Datum.");
    }
}
