using System.Collections.ObjectModel;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Expandiert VEVENT-Wiederholungen mit hartem Arbeits- und Speicherlimit.</summary>
public static class CalendarRecurrenceExpander
{
    /// <summary>
    /// Expandiert zeitbehaftete Termine in einem halboffenen Bereich [rangeStart, rangeEndExclusive).
    /// Auch Termine, die bereits vor rangeStart begannen und in den Bereich hineinreichen, werden geliefert.
    /// Floating-Werte verwenden floatingTimeZone; ohne Angabe ist das UTC.
    /// </summary>
    public static IReadOnlyList<CalendarOccurrence> Expand(
        CalendarEventDefinition eventDefinition,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEndExclusive,
        IEnumerable<CalendarDateValue>? additionalExcludedDates = null,
        TimeZoneInfo? floatingTimeZone = null,
        int maxExpansionSteps = CalendarLimits.MaxRecurrenceExpansionSteps)
    {
        ArgumentNullException.ThrowIfNull(eventDefinition);
        if (rangeEndExclusive <= rangeStart)
        {
            throw new ArgumentException("rangeEndExclusive muss nach rangeStart liegen.", nameof(rangeEndExclusive));
        }

        ValidateStepLimit(maxExpansionSteps);
        var zone = floatingTimeZone ?? TimeZoneInfo.Utc;
        if (eventDefinition.IsAllDay)
        {
            var from = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(rangeStart, zone).DateTime);
            var to = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(rangeEndExclusive, zone).DateTime);
            if (to <= from) throw new ArgumentException("Der ganztägige Bereich ist leer.", nameof(rangeEndExclusive));
            var exclusions = additionalExcludedDates?.Select(value => RequireAllDay(value)).ToArray();
            return ExpandCore(eventDefinition,
                ExpansionRange.ForAllDay(from, to), exclusions, maxExpansionSteps);
        }

        return ExpandCore(eventDefinition,
            ExpansionRange.ForTimed(rangeStart, rangeEndExclusive, zone), additionalExcludedDates, maxExpansionSteps);
    }

    /// <summary>Expandiert ganztägige Termine mit exklusivem DateOnly-Endwert.</summary>
    public static IReadOnlyList<CalendarOccurrence> ExpandAllDay(
        CalendarEventDefinition eventDefinition,
        DateOnly rangeStart,
        DateOnly rangeEndExclusive,
        IEnumerable<DateOnly>? additionalExcludedDates = null,
        int maxExpansionSteps = CalendarLimits.MaxRecurrenceExpansionSteps)
    {
        ArgumentNullException.ThrowIfNull(eventDefinition);
        if (!eventDefinition.IsAllDay)
        {
            throw new ArgumentException("ExpandAllDay erwartet einen ganztägigen Termin.", nameof(eventDefinition));
        }

        if (rangeEndExclusive <= rangeStart)
        {
            throw new ArgumentException("rangeEndExclusive muss nach rangeStart liegen.", nameof(rangeEndExclusive));
        }

        ValidateStepLimit(maxExpansionSteps);
        var exclusions = additionalExcludedDates?.Select(CalendarDateValue.FromDate).ToArray();
        return ExpandCore(eventDefinition,
            ExpansionRange.ForAllDay(rangeStart, rangeEndExclusive), exclusions, maxExpansionSteps);
    }

    private static IReadOnlyList<CalendarOccurrence> ExpandCore(
        CalendarEventDefinition eventDefinition,
        ExpansionRange range,
        IEnumerable<CalendarDateValue>? additionalExcludedDates,
        int maxExpansionSteps)
    {
        if (eventDefinition.IsAllDay != range.IsAllDay)
        {
            throw new ArgumentException("Termin und Bereich haben unterschiedliche Werttypen.");
        }

        var rule = eventDefinition.RecurrenceRule is null
            ? null
            : CalendarRecurrenceRule.Parse(eventDefinition.RecurrenceRule);
        ValidateRule(eventDefinition, rule);

        var comparisonZone = GetComparisonZone(eventDefinition, range.FloatingTimeZone);
        var exclusions = new ExclusionSet(eventDefinition.IsAllDay, comparisonZone);
        foreach (var excluded in eventDefinition.ExcludedDates) exclusions.Add(excluded);
        if (additionalExcludedDates is not null)
        {
            foreach (var excluded in additionalExcludedDates) exclusions.Add(excluded);
        }

        var budget = new ExpansionBudget(maxExpansionSteps);
        var occurrences = new List<CalendarOccurrence>();
        if (rule is null)
        {
            budget.Step();
            TryAddOccurrence(eventDefinition, eventDefinition.Start, range, comparisonZone, exclusions, occurrences);
            return ReadOnly(occurrences);
        }

        // DTSTART gehört zur Recurrence-Set und zählt auch dann zu COUNT,
        // wenn EXDATE diese Instanz später entfernt.
        long generated = 0;
        budget.Step();
        generated++;
        TryAddOccurrence(eventDefinition, eventDefinition.Start, range, comparisonZone, exclusions, occurrences);
        if (rule.Count == generated || IsAfterUntil(eventDefinition.Start, rule.Until, eventDefinition, comparisonZone))
        {
            return ReadOnly(occurrences);
        }

        if (StartsAtOrAfterRangeEnd(eventDefinition.Start, range, comparisonZone))
        {
            return ReadOnly(occurrences);
        }

        var periodIndex = 0L;
        while (true)
        {
            var candidates = GeneratePeriod(rule, eventDefinition.Start, periodIndex);
            var periodLowerBound = GetPeriodLowerBound(rule, eventDefinition.Start, periodIndex);

            if (periodIndex > 0 && periodLowerBound is not null &&
                StartsAtOrAfterRangeEnd(periodLowerBound.Value, range, comparisonZone))
            {
                break;
            }

            if (rule.Until is not null && periodLowerBound is not null &&
                IsAfterUntil(periodLowerBound.Value, rule.Until, eventDefinition, comparisonZone))
            {
                break;
            }

            // Ein erzeugter Kandidat ist ein Expansion-Schritt; eine leere
            // Periode zählt ebenfalls, damit filtrelose Endlosregeln begrenzen sind.
            if (candidates.Count == 0) budget.Step();
            foreach (var candidate in candidates)
            {
                // Im ersten Periodenblock liegt DTSTART bereits im Ergebnis.
                if (periodIndex == 0 && CompareLocal(candidate, eventDefinition.Start) <= 0) continue;
                budget.Step();

                if (rule.Until is not null &&
                    CompareToUntil(candidate, rule.Until.Value, eventDefinition, comparisonZone) > 0)
                {
                    return ReadOnly(occurrences);
                }

                generated++;
                if (rule.Count is not null && generated > rule.Count.Value) return ReadOnly(occurrences);
                TryAddOccurrence(eventDefinition, candidate, range, comparisonZone, exclusions, occurrences);
                if (rule.Count == generated) return ReadOnly(occurrences);
            }

            if (rule.Count == generated) return ReadOnly(occurrences);
            if (candidates.Count > 0 && candidates.All(candidate =>
                    StartsAtOrAfterRangeEnd(candidate, range, comparisonZone)))
            {
                break;
            }

            if (periodLowerBound is not null && StartsAtOrAfterRangeEnd(periodLowerBound.Value, range, comparisonZone)) break;
            periodIndex++;
        }

        return ReadOnly(occurrences);
    }

    private static void ValidateRule(CalendarEventDefinition eventDefinition, CalendarRecurrenceRule? rule)
    {
        if (rule is null) return;
        if (eventDefinition.IsAllDay && rule.Until is { IsAllDay: false })
        {
            throw new CalendarRecurrenceException("UNTIL muss bei einem ganztägigen Termin ein Datum sein.");
        }

        if (!eventDefinition.IsAllDay && rule.Until is { IsAllDay: true })
        {
            throw new CalendarRecurrenceException("UNTIL muss bei einem zeitbehafteten Termin eine Datum-Uhrzeit sein.");
        }

        if ((rule.Frequency is CalendarRecurrenceFrequency.Daily or CalendarRecurrenceFrequency.Weekly) &&
            rule.ByDay.Any(day => day.Ordinal != 0))
        {
            throw new CalendarRecurrenceException("BYDAY-Ordinale sind bei DAILY/WEEKLY nicht zulässig.");
        }

        if (rule.ByMonthDay.Count > 0 && rule.ByDay.Any(day => day.Ordinal != 0))
        {
            throw new CalendarRecurrenceException(
                "BYDAY-Ordinale zusammen mit BYMONTHDAY werden nicht unterstützt.");
        }
    }

    private static TimeZoneInfo GetComparisonZone(CalendarEventDefinition eventDefinition, TimeZoneInfo? floatingTimeZone)
    {
        return eventDefinition.Start.Kind switch
        {
            CalendarDateValueKind.Zoned => CalendarTimeZones.Resolve(eventDefinition.Start.TimeZoneId),
            CalendarDateValueKind.Utc => TimeZoneInfo.Utc,
            _ => floatingTimeZone ?? TimeZoneInfo.Utc,
        };
    }

    private static CalendarDateValue RequireAllDay(CalendarDateValue value)
    {
        if (!value.IsAllDay) throw new CalendarRecurrenceException("Ganztägige Expansion erwartet Datums-Ausschlüsse.");
        return value;
    }

    private static void TryAddOccurrence(
        CalendarEventDefinition eventDefinition,
        CalendarDateValue start,
        ExpansionRange range,
        TimeZoneInfo comparisonZone,
        ExclusionSet exclusions,
        List<CalendarOccurrence> occurrences)
    {
        if (exclusions.Contains(start, comparisonZone)) return;
        var end = EndForStart(eventDefinition, start);
        if (!OverlapsRange(start, end, range, comparisonZone)) return;
        occurrences.Add(new CalendarOccurrence(eventDefinition, start, end));
    }

    private static CalendarDateValue EndForStart(CalendarEventDefinition eventDefinition, CalendarDateValue start)
    {
        try
        {
            if (eventDefinition.IsAllDay)
            {
                return CalendarDateValue.FromDate(start.Date.AddDays(eventDefinition.AllDayDurationDays));
            }

            if (start.Kind == CalendarDateValueKind.Zoned)
            {
                var instant = start.Value + eventDefinition.TimedDuration;
                var timeZone = CalendarTimeZones.Resolve(start.TimeZoneId);
                return CalendarDateValue.FromZonedInstant(instant, start.TimeZoneId!, timeZone);
            }

            if (start.Kind == CalendarDateValueKind.Utc)
            {
                return CalendarDateValue.FromUtc(start.Value + eventDefinition.TimedDuration);
            }

            return start.WithLocalDateTime(start.LocalDateTime + eventDefinition.TimedDuration);
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException)
        {
            throw new CalendarRecurrenceException("Die Termininstanz überschreitet den Datumsbereich.", exception);
        }
    }

    private static bool OverlapsRange(
        CalendarDateValue start,
        CalendarDateValue end,
        ExpansionRange range,
        TimeZoneInfo comparisonZone)
    {
        if (range.IsAllDay)
        {
            return end.Date > range.AllDayStart && start.Date < range.AllDayEnd;
        }

        var startUtc = start.ToUniversalTime(comparisonZone);
        var endUtc = end.ToUniversalTime(comparisonZone);
        return startUtc < range.TimedEnd &&
               (endUtc > range.TimedStart || endUtc == startUtc && startUtc >= range.TimedStart);
    }

    private static bool StartsAtOrAfterRangeEnd(
        CalendarDateValue value, ExpansionRange range, TimeZoneInfo comparisonZone)
    {
        return range.IsAllDay
            ? value.Date >= range.AllDayEnd
            : value.ToUniversalTime(comparisonZone) >= range.TimedEnd;
    }

    private static bool IsAfterUntil(
        CalendarDateValue value,
        CalendarDateValue? until,
        CalendarEventDefinition eventDefinition,
        TimeZoneInfo comparisonZone) =>
        until is not null && CompareToUntil(value, until.Value, eventDefinition, comparisonZone) > 0;

    private static int CompareToUntil(
        CalendarDateValue value,
        CalendarDateValue until,
        CalendarEventDefinition eventDefinition,
        TimeZoneInfo comparisonZone)
    {
        if (value.IsAllDay && until.IsAllDay) return value.Date.CompareTo(until.Date);
        if (value.IsAllDay != until.IsAllDay)
        {
            throw new CalendarRecurrenceException("DTSTART und UNTIL haben unterschiedliche Werttypen.");
        }

        var valueUtc = value.ToUniversalTime(comparisonZone);
        var untilUtc = until.ToUniversalTime(comparisonZone);
        return valueUtc.CompareTo(untilUtc);
    }

    private static int CompareLocal(CalendarDateValue left, CalendarDateValue right)
    {
        if (left.IsAllDay && right.IsAllDay) return left.Date.CompareTo(right.Date);
        return left.LocalDateTime.CompareTo(right.LocalDateTime);
    }

    private static List<CalendarDateValue> GeneratePeriod(
        CalendarRecurrenceRule rule, CalendarDateValue template, long periodIndex)
    {
        var dates = rule.Frequency switch
        {
            CalendarRecurrenceFrequency.Daily => GenerateDaily(rule, template, periodIndex),
            CalendarRecurrenceFrequency.Weekly => GenerateWeekly(rule, template, periodIndex),
            CalendarRecurrenceFrequency.Monthly => GenerateMonthly(rule, template, periodIndex),
            CalendarRecurrenceFrequency.Yearly => GenerateYearly(rule, template, periodIndex),
            _ => throw new CalendarRecurrenceException("Unbekannte Wiederholungsfrequenz."),
        };

        dates = ApplyCommonFilters(dates, rule);
        dates = ApplySetPositions(dates, rule);
        var result = new List<CalendarDateValue>(dates.Count);
        foreach (var date in dates)
        {
            var candidate = CreateCandidate(date, template);
            if (candidate is not null) result.Add(candidate.Value);
        }

        result.Sort((left, right) => CompareLocal(left, right));
        return result;
    }

    private static List<DateOnly> GenerateDaily(
        CalendarRecurrenceRule rule, CalendarDateValue template, long periodIndex)
    {
        var date = AddDays(template.Date, checked(periodIndex * rule.Interval));
        return [date];
    }

    private static List<DateOnly> GenerateWeekly(
        CalendarRecurrenceRule rule, CalendarDateValue template, long periodIndex)
    {
        var anchorWeek = AddDays(template.Date, -DayDistance(template.Date.DayOfWeek, rule.WeekStart));
        var week = AddDays(anchorWeek, checked(periodIndex * rule.Interval * 7));
        var weekdays = rule.ByDay.Count == 0
            ? [template.Date.DayOfWeek]
            : rule.ByDay.Select(day => day.DayOfWeek).ToList();
        var result = new List<DateOnly>(weekdays.Count);
        foreach (var weekday in weekdays.Distinct())
        {
            result.Add(AddDays(week, DayDistance(week.DayOfWeek, weekday)));
        }

        return result;
    }

    private static List<DateOnly> GenerateMonthly(
        CalendarRecurrenceRule rule, CalendarDateValue template, long periodIndex)
    {
        var (year, month) = AddMonths(template.Date.Year, template.Date.Month,
            checked(periodIndex * rule.Interval));
        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = monthStart.AddDays(DateTime.DaysInMonth(year, month) - 1);
        var result = new List<DateOnly>();

        if (rule.ByMonthDay.Count > 0)
        {
            foreach (var monthDay in rule.ByMonthDay)
            {
                var date = ResolveMonthDay(year, month, monthDay);
                if (date is not null) result.Add(date.Value);
            }
        }
        else if (rule.ByDay.Count > 0)
        {
            foreach (var weekday in rule.ByDay)
            {
                AddWeekdayOccurrences(result, monthStart, monthEnd, weekday);
            }
        }
        else if (template.Date.Day <= DateTime.DaysInMonth(year, month))
        {
            result.Add(new DateOnly(year, month, template.Date.Day));
        }

        return result;
    }

    private static List<DateOnly> GenerateYearly(
        CalendarRecurrenceRule rule, CalendarDateValue template, long periodIndex)
    {
        var year = AddYear(template.Date.Year, checked(periodIndex * rule.Interval));
        var yearStart = new DateOnly(year, 1, 1);
        var yearEnd = new DateOnly(year, 12, 31);
        var months = rule.ByMonth.Count > 0
            ? rule.ByMonth.ToList()
            : rule.ByMonthDay.Count > 0
                ? Enumerable.Range(1, 12).ToList()
                : [template.Date.Month];
        var result = new List<DateOnly>();

        if (rule.ByMonthDay.Count > 0)
        {
            foreach (var month in months)
            {
                foreach (var monthDay in rule.ByMonthDay)
                {
                    var date = ResolveMonthDay(year, month, monthDay);
                    if (date is not null) result.Add(date.Value);
                }
            }
        }
        else if (rule.ByDay.Count > 0)
        {
            if (rule.ByMonth.Count > 0)
            {
                foreach (var month in months)
                {
                    var monthStart = new DateOnly(year, month, 1);
                    var monthEnd = monthStart.AddDays(DateTime.DaysInMonth(year, month) - 1);
                    foreach (var weekday in rule.ByDay)
                    {
                        AddWeekdayOccurrences(result, monthStart, monthEnd, weekday);
                    }
                }
            }
            else
            {
                foreach (var weekday in rule.ByDay)
                {
                    AddWeekdayOccurrences(result, yearStart, yearEnd, weekday);
                }
            }
        }
        else
        {
            foreach (var month in months)
            {
                if (template.Date.Day <= DateTime.DaysInMonth(year, month))
                {
                    result.Add(new DateOnly(year, month, template.Date.Day));
                }
            }
        }

        return result;
    }

    private static void AddWeekdayOccurrences(
        List<DateOnly> result,
        DateOnly periodStart,
        DateOnly periodEnd,
        CalendarRecurrenceWeekday weekday)
    {
        if (weekday.Ordinal == 0)
        {
            var firstDate = AddDays(periodStart, DayDistance(periodStart.DayOfWeek, weekday.DayOfWeek));
            while (firstDate <= periodEnd)
            {
                result.Add(firstDate);
                firstDate = AddDays(firstDate, 7);
            }

            return;
        }

        DateOnly date;
        if (weekday.Ordinal > 0)
        {
            date = AddDays(periodStart, DayDistance(periodStart.DayOfWeek, weekday.DayOfWeek));
            date = AddDays(date, (weekday.Ordinal - 1) * 7);
            if (date <= periodEnd) result.Add(date);
        }
        else
        {
            // Rückwärts vom Periodenende zum letzten passenden Wochentag.
            date = AddDays(periodEnd, -DayDistance(weekday.DayOfWeek, periodEnd.DayOfWeek));
            date = AddDays(date, (weekday.Ordinal + 1) * 7);
            if (date >= periodStart) result.Add(date);
        }
    }

    private static List<DateOnly> ApplyCommonFilters(List<DateOnly> dates, CalendarRecurrenceRule rule)
    {
        var result = new List<DateOnly>(dates.Count);
        foreach (var date in dates)
        {
            if (rule.ByMonth.Count > 0 && !rule.ByMonth.Contains(date.Month)) continue;
            if (rule.ByMonthDay.Count > 0 && !MatchesMonthDay(date, rule.ByMonthDay)) continue;
            if ((rule.Frequency is CalendarRecurrenceFrequency.Daily or CalendarRecurrenceFrequency.Weekly) ||
                rule.ByMonthDay.Count > 0)
            {
                if (rule.ByDay.Count > 0 && !rule.ByDay.Any(day => day.DayOfWeek == date.DayOfWeek)) continue;
            }

            result.Add(date);
        }

        return result;
    }

    private static bool MatchesMonthDay(DateOnly date, IReadOnlyList<int> monthDays) =>
        monthDays.Any(monthDay => ResolveMonthDay(date.Year, date.Month, monthDay) == date);

    private static List<DateOnly> ApplySetPositions(List<DateOnly> dates, CalendarRecurrenceRule rule)
    {
        var distinct = dates.Distinct().OrderBy(date => date).ToList();
        if (rule.BySetPosition.Count == 0 || distinct.Count == 0) return distinct;
        var result = new List<DateOnly>();
        foreach (var position in rule.BySetPosition)
        {
            var index = position > 0 ? position - 1 : distinct.Count + position;
            if (index >= 0 && index < distinct.Count && !result.Contains(distinct[index])) result.Add(distinct[index]);
        }

        result.Sort();
        return result;
    }

    private static CalendarDateValue? CreateCandidate(DateOnly date, CalendarDateValue template)
    {
        var local = date.ToDateTime(TimeOnly.FromDateTime(template.LocalDateTime));
        return template.Kind switch
        {
            CalendarDateValueKind.Date => CalendarDateValue.FromDate(date),
            CalendarDateValueKind.Floating => CalendarDateValue.FromFloating(local),
            CalendarDateValueKind.Utc => CalendarDateValue.FromUtc(new DateTimeOffset(local, TimeSpan.Zero)),
            CalendarDateValueKind.Zoned => CalendarDateValue.TryFromTimeZone(
                local, template.TimeZoneId!, CalendarTimeZones.Resolve(template.TimeZoneId), out var value)
                ? value
                : null,
            _ => null,
        };
    }

    private static CalendarDateValue? GetPeriodLowerBound(
        CalendarRecurrenceRule rule, CalendarDateValue template, long periodIndex)
    {
        DateOnly date;
        switch (rule.Frequency)
        {
            case CalendarRecurrenceFrequency.Daily:
                date = AddDays(template.Date, checked(periodIndex * rule.Interval));
                break;
            case CalendarRecurrenceFrequency.Weekly:
                date = AddDays(
                    AddDays(template.Date, -DayDistance(template.Date.DayOfWeek, rule.WeekStart)),
                    checked(periodIndex * rule.Interval * 7));
                break;
            case CalendarRecurrenceFrequency.Monthly:
                var (year, month) = AddMonths(template.Date.Year, template.Date.Month,
                    checked(periodIndex * rule.Interval));
                date = new DateOnly(year, month, 1);
                break;
            case CalendarRecurrenceFrequency.Yearly:
                date = new DateOnly(AddYear(template.Date.Year, checked(periodIndex * rule.Interval)), 1, 1);
                break;
            default:
                throw new CalendarRecurrenceException("Unbekannte Wiederholungsfrequenz.");
        }

        return CreateCandidate(date, template);
    }

    private static DateOnly AddDays(DateOnly date, long days)
    {
        if (days is < int.MinValue or > int.MaxValue)
        {
            throw new CalendarRecurrenceException("Der RRULE-Datumsbereich ist zu groß.");
        }

        try
        {
            return date.AddDays((int)days);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new CalendarRecurrenceException("Der RRULE-Datumsbereich ist zu groß.", exception);
        }
    }

    private static (int Year, int Month) AddMonths(int year, int month, long offset)
    {
        try
        {
            var total = checked((long)year * 12 + month - 1 + offset);
            var resultYear = total / 12;
            var resultMonth = (int)(total % 12) + 1;
            if (resultMonth <= 0) resultMonth += 12;
            if (resultYear is < 1 or > 9999) throw new CalendarRecurrenceException("Der RRULE-Jahresbereich ist zu groß.");
            return ((int)resultYear, resultMonth);
        }
        catch (OverflowException exception)
        {
            throw new CalendarRecurrenceException("Der RRULE-Datumsbereich ist zu groß.", exception);
        }
    }

    private static int AddYear(int year, long offset)
    {
        try
        {
            var result = checked(year + offset);
            if (result is < 1 or > 9999) throw new CalendarRecurrenceException("Der RRULE-Jahresbereich ist zu groß.");
            return (int)result;
        }
        catch (OverflowException exception)
        {
            throw new CalendarRecurrenceException("Der RRULE-Datumsbereich ist zu groß.", exception);
        }
    }

    private static DateOnly? ResolveMonthDay(int year, int month, int monthDay)
    {
        var days = DateTime.DaysInMonth(year, month);
        var day = monthDay > 0 ? monthDay : days + monthDay + 1;
        return day >= 1 && day <= days ? new DateOnly(year, month, day) : (DateOnly?)null;
    }

    private static int DayDistance(DayOfWeek from, DayOfWeek to) => ((int)to - (int)from + 7) % 7;

    private static void ValidateStepLimit(int maxExpansionSteps)
    {
        if (maxExpansionSteps is < 1 or > CalendarLimits.MaxRecurrenceExpansionSteps)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExpansionSteps),
                $"maxExpansionSteps muss zwischen 1 und {CalendarLimits.MaxRecurrenceExpansionSteps} liegen.");
        }
    }

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> values) =>
        new ReadOnlyCollection<T>(values.ToList());

    private sealed class ExpansionBudget
    {
        private readonly int _maximum;
        private int _steps;

        public ExpansionBudget(int maximum) => _maximum = maximum;

        public void Step()
        {
            _steps++;
            if (_steps > _maximum)
            {
                throw new CalendarRecurrenceException(
                    $"Die RRULE-Expansion überschreitet das Limit von {_maximum} Schritten.");
            }
        }
    }

    private sealed class ExclusionSet
    {
        private readonly bool _allDay;
        private readonly TimeZoneInfo _comparisonZone;
        private readonly HashSet<DateOnly> _dates = [];
        private readonly HashSet<DateTime> _instants = [];

        public ExclusionSet(bool allDay, TimeZoneInfo comparisonZone)
        {
            _allDay = allDay;
            _comparisonZone = comparisonZone;
        }

        public void Add(CalendarDateValue value)
        {
            if (_allDay)
            {
                if (!value.IsAllDay) throw new CalendarRecurrenceException("EXDATE muss ganztägig sein.");
                _dates.Add(value.Date);
            }
            else
            {
                if (value.IsAllDay) throw new CalendarRecurrenceException("EXDATE muss eine Datum-Uhrzeit sein.");
                _instants.Add(value.ToUniversalTime(_comparisonZone).UtcDateTime);
            }
        }

        public bool Contains(CalendarDateValue value, TimeZoneInfo comparisonZone)
        {
            return _allDay ? _dates.Contains(value.Date) : _instants.Contains(value.ToUniversalTime(comparisonZone).UtcDateTime);
        }
    }

    private readonly record struct ExpansionRange
    {
        private ExpansionRange(
            bool isAllDay,
            DateTimeOffset timedStart,
            DateTimeOffset timedEnd,
            DateOnly allDayStart,
            DateOnly allDayEnd,
            TimeZoneInfo? floatingTimeZone)
        {
            IsAllDay = isAllDay;
            TimedStart = timedStart;
            TimedEnd = timedEnd;
            AllDayStart = allDayStart;
            AllDayEnd = allDayEnd;
            FloatingTimeZone = floatingTimeZone;
        }

        public bool IsAllDay { get; }
        public DateTimeOffset TimedStart { get; }
        public DateTimeOffset TimedEnd { get; }
        public DateOnly AllDayStart { get; }
        public DateOnly AllDayEnd { get; }
        public TimeZoneInfo? FloatingTimeZone { get; }

        public static ExpansionRange ForTimed(
            DateTimeOffset start, DateTimeOffset end, TimeZoneInfo? floatingTimeZone) =>
            new(false, start, end, default, default, floatingTimeZone);

        public static ExpansionRange ForAllDay(DateOnly start, DateOnly end) =>
            new(true, default, default, start, end, null);
    }
}
