using System.Collections.ObjectModel;

namespace Orboard.Modules.HomeCloud.Services;

public enum GermanState
{
    BadenWuerttemberg,
    Bayern,
    Berlin,
    Brandenburg,
    Bremen,
    Hamburg,
    Hessen,
    MecklenburgVorpommern,
    Niedersachsen,
    NordrheinWestfalen,
    RheinlandPfalz,
    Saarland,
    Sachsen,
    SachsenAnhalt,
    SchleswigHolstein,
    Thueringen,
}

public sealed record GermanHoliday(DateOnly Date, string Name);

/// <summary>Deutsche gesetzliche Feiertage nach Bundesland, einschließlich Ostersonntag.</summary>
public static class GermanHolidayCalendar
{
    private const int MaxRangeDays = 100 * 366;

    public static IReadOnlyList<GermanState> States { get; } =
        Array.AsReadOnly(Enum.GetValues<GermanState>());

    /// <summary>Gregorianischer Ostersonntag (Computus), für 1583 bis 9999.</summary>
    public static DateOnly GetEasterSunday(int year)
    {
        if (year is < 1583 or > 9999)
        {
            throw new ArgumentOutOfRangeException(nameof(year), "Der gregorianische Ostercomputus startet 1583.");
        }

        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = (19 * a + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + 2 * e + 2 * i - h - k) % 7;
        var m = (a + 11 * h + 22 * l) / 451;
        var month = (h + l - 7 * m + 114) / 31;
        var day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateOnly(year, month, day);
    }

    public static IReadOnlyList<GermanHoliday> GetHolidays(int year, GermanState? state)
    {
        ValidateYear(year);
        if (state is { } selected) ValidateState(selected);
        var holidays = new List<GermanHoliday>();
        var easter = GetEasterSunday(year);
        var fourthAdvent = GetFourthAdvent(year);

        void Add(DateOnly date, string name) => holidays.Add(new GermanHoliday(date, name));
        void AddFor(GermanState required, DateOnly date, string name)
        {
            if (state == required) Add(date, name);
        }
        void AddForAny(DateOnly date, string name, params GermanState[] states)
        {
            if (state is { } selected && states.Contains(selected)) Add(date, name);
        }

        Add(new DateOnly(year, 1, 1), "Neujahr");
        AddForAny(new DateOnly(year, 1, 6), "Heilige Drei Könige",
            GermanState.BadenWuerttemberg, GermanState.Bayern, GermanState.SachsenAnhalt);
        AddForAny(new DateOnly(year, 3, 8), "Internationaler Frauentag",
            GermanState.Berlin, GermanState.MecklenburgVorpommern);
        Add(easter.AddDays(-2), "Karfreitag");
        AddFor(GermanState.Brandenburg, easter, "Ostersonntag");
        Add(easter.AddDays(1), "Ostermontag");
        Add(new DateOnly(year, 5, 1), "Tag der Arbeit");
        Add(easter.AddDays(39), "Christi Himmelfahrt");
        AddFor(GermanState.Brandenburg, easter.AddDays(49), "Pfingstsonntag");
        Add(easter.AddDays(50), "Pfingstmontag");
        AddForAny(easter.AddDays(60), "Fronleichnam", GermanState.BadenWuerttemberg,
            GermanState.Bayern, GermanState.Hessen, GermanState.NordrheinWestfalen,
            GermanState.RheinlandPfalz, GermanState.Saarland);
        AddForAny(new DateOnly(year, 8, 15), "Mariä Himmelfahrt", GermanState.Bayern, GermanState.Saarland);
        AddFor(GermanState.Thueringen, new DateOnly(year, 9, 20), "Weltkindertag");
        Add(new DateOnly(year, 10, 3), "Tag der Deutschen Einheit");
        AddForAny(new DateOnly(year, 10, 31), "Reformationstag", GermanState.Brandenburg,
            GermanState.Bremen, GermanState.Hamburg, GermanState.MecklenburgVorpommern,
            GermanState.Niedersachsen, GermanState.Sachsen, GermanState.SachsenAnhalt,
            GermanState.SchleswigHolstein, GermanState.Thueringen);
        AddForAny(new DateOnly(year, 11, 1), "Allerheiligen", GermanState.BadenWuerttemberg,
            GermanState.Bayern, GermanState.NordrheinWestfalen, GermanState.RheinlandPfalz,
            GermanState.Saarland);
        AddFor(GermanState.Sachsen, fourthAdvent.AddDays(-32), "Buß- und Bettag");
        Add(new DateOnly(year, 12, 25), "1. Weihnachtstag");
        Add(new DateOnly(year, 12, 26), "2. Weihnachtstag");
        if (state == GermanState.Berlin && year == 2025) Add(new DateOnly(year, 5, 8), "Tag der Befreiung");
        if (state == GermanState.Berlin && year == 2028) Add(new DateOnly(year, 6, 17), "75. Jahrestag des Volksaufstands");

        return new ReadOnlyCollection<GermanHoliday>(holidays
            .OrderBy(holiday => holiday.Date).ThenBy(holiday => holiday.Name, StringComparer.Ordinal).ToList());
    }

    /// <summary>Bekannte Tage, die nicht gesetzlicher Feiertag sind.</summary>
    public static IReadOnlyList<GermanHoliday> GetSpecialDays(int year)
    {
        ValidateYear(year);
        var easter = GetEasterSunday(year);
        var fourthAdvent = GetFourthAdvent(year);
        return new ReadOnlyCollection<GermanHoliday>(new[]
        {
            new GermanHoliday(new DateOnly(year, 2, 14), "Valentinstag"),
            new GermanHoliday(easter.AddDays(-48), "Rosenmontag"),
            new GermanHoliday(easter.AddDays(-46), "Aschermittwoch"),
            new GermanHoliday(NthWeekday(year, 3, DayOfWeek.Sunday, -1), "Beginn der Sommerzeit"),
            new GermanHoliday(easter, "Ostersonntag"),
            new GermanHoliday(NthWeekday(year, 5, DayOfWeek.Sunday, 2), "Muttertag"),
            new GermanHoliday(easter.AddDays(39), "Vatertag"),
            new GermanHoliday(easter.AddDays(49), "Pfingstsonntag"),
            new GermanHoliday(NthWeekday(year, 10, DayOfWeek.Sunday, -1), "Ende der Sommerzeit"),
            new GermanHoliday(new DateOnly(year, 10, 31), "Halloween"),
            new GermanHoliday(new DateOnly(year, 11, 11), "Martinstag"),
            new GermanHoliday(fourthAdvent.AddDays(-35), "Volkstrauertag"),
            new GermanHoliday(fourthAdvent.AddDays(-28), "Totensonntag"),
            new GermanHoliday(fourthAdvent.AddDays(-21), "1. Advent"),
            new GermanHoliday(fourthAdvent.AddDays(-14), "2. Advent"),
            new GermanHoliday(fourthAdvent.AddDays(-7), "3. Advent"),
            new GermanHoliday(fourthAdvent, "4. Advent"),
            new GermanHoliday(new DateOnly(year, 12, 6), "Nikolaus"),
            new GermanHoliday(new DateOnly(year, 12, 24), "Heiligabend"),
            new GermanHoliday(new DateOnly(year, 12, 31), "Silvester"),
        }.OrderBy(day => day.Date).ThenBy(day => day.Name, StringComparer.Ordinal).ToList());
    }

    /// <summary>Liefert Feiertage im halboffenen Bereich [start, endExclusive).</summary>
    public static IReadOnlyList<GermanHoliday> GetHolidays(
        DateOnly start, DateOnly endExclusive, GermanState? state)
    {
        if (endExclusive <= start) throw new ArgumentException("endExclusive muss nach start liegen.", nameof(endExclusive));
        if ((endExclusive.DayNumber - start.DayNumber) > MaxRangeDays)
        {
            throw new ArgumentException("Der Feiertagszeitraum ist auf 100 Jahre begrenzt.", nameof(endExclusive));
        }

        if (state is { } selected) ValidateState(selected);
        var result = new List<GermanHoliday>();
        var lastDate = endExclusive.AddDays(-1);
        for (var year = start.Year; year <= lastDate.Year; year++)
        {
            result.AddRange(GetHolidays(year, state).Where(holiday =>
                holiday.Date >= start && holiday.Date < endExclusive));
        }

        return new ReadOnlyCollection<GermanHoliday>(result
            .OrderBy(holiday => holiday.Date).ThenBy(holiday => holiday.Name, StringComparer.Ordinal).ToList());
    }

    public static bool IsHoliday(DateOnly date, GermanState? state) =>
        GetHolidays(date.Year, state).Any(holiday => holiday.Date == date);

    public static GermanHoliday? GetHoliday(DateOnly date, GermanState? state) =>
        GetHolidays(date.Year, state).FirstOrDefault(holiday => holiday.Date == date);

    /// <summary>ISO-3166-2-Code für OpenHolidays, beispielsweise DE-BW.</summary>
    public static string GetStateCode(GermanState state)
    {
        ValidateState(state);
        return state switch
        {
            GermanState.BadenWuerttemberg => "DE-BW",
            GermanState.Bayern => "DE-BY",
            GermanState.Berlin => "DE-BE",
            GermanState.Brandenburg => "DE-BB",
            GermanState.Bremen => "DE-HB",
            GermanState.Hamburg => "DE-HH",
            GermanState.Hessen => "DE-HE",
            GermanState.MecklenburgVorpommern => "DE-MV",
            GermanState.Niedersachsen => "DE-NI",
            GermanState.NordrheinWestfalen => "DE-NW",
            GermanState.RheinlandPfalz => "DE-RP",
            GermanState.Saarland => "DE-SL",
            GermanState.Sachsen => "DE-SN",
            GermanState.SachsenAnhalt => "DE-ST",
            GermanState.SchleswigHolstein => "DE-SH",
            GermanState.Thueringen => "DE-TH",
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
    }

    /// <summary>Akzeptiert ISO-Codes (DE-BW/BW) und deutsche bzw. englische Enum-Namen.</summary>
    public static bool TryParseState(string? value, out GermanState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var normalized = NormalizeStateName(value);
        state = normalized switch
        {
            "bw" or "de bw" or "badenwuerttemberg" => GermanState.BadenWuerttemberg,
            "by" or "de by" or "bayern" or "bavaria" => GermanState.Bayern,
            "be" or "de be" or "berlin" => GermanState.Berlin,
            "bb" or "de bb" or "brandenburg" => GermanState.Brandenburg,
            "hb" or "de hb" or "bremen" => GermanState.Bremen,
            "hh" or "de hh" or "hamburg" => GermanState.Hamburg,
            "he" or "de he" or "hessen" or "hesse" => GermanState.Hessen,
            "mv" or "de mv" or "mecklenburgvorpommern" or "mecklenburgwestpommern" => GermanState.MecklenburgVorpommern,
            "ni" or "de ni" or "niedersachsen" or "lowersaxony" => GermanState.Niedersachsen,
            "nw" or "de nw" or "nordrheinwestfalen" or "northrhinewestphalia" => GermanState.NordrheinWestfalen,
            "rp" or "de rp" or "rheinlandpfalz" or "rhinelandpalatinate" => GermanState.RheinlandPfalz,
            "sl" or "de sl" or "saarland" => GermanState.Saarland,
            "sn" or "de sn" or "sachsen" or "saxony" => GermanState.Sachsen,
            "st" or "de st" or "sachsenanhalt" or "saxonyanhalt" => GermanState.SachsenAnhalt,
            "sh" or "de sh" or "schleswigholstein" => GermanState.SchleswigHolstein,
            "th" or "de th" or "thueren" or "thueringen" or "thuringia" => GermanState.Thueringen,
            _ => (GermanState)(-1),
        };
        if (!Enum.IsDefined(state))
        {
            state = default;
            return false;
        }

        return true;
    }

    private static string NormalizeStateName(string value)
    {
        var normalized = value.Trim().ToLowerInvariant()
            .Replace("ä", "ae", StringComparison.Ordinal)
            .Replace("ö", "oe", StringComparison.Ordinal)
            .Replace("ü", "ue", StringComparison.Ordinal)
            .Replace("ß", "ss", StringComparison.Ordinal);
        var result = new System.Text.StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (char.IsLetterOrDigit(character)) result.Append(character);
        }

        // Codes wie DE-BW werden zu "de bw"; Enum-Namen bleiben ohne Leerzeichen.
        var compact = result.ToString();
        return compact.StartsWith("de", StringComparison.Ordinal) && compact.Length == 4
            ? "de " + compact[2..]
            : compact;
    }

    private static DateOnly GetFourthAdvent(int year)
    {
        var christmasEve = new DateOnly(year, 12, 24);
        var sunday = (int)christmasEve.DayOfWeek;
        return christmasEve.AddDays(-sunday);
    }

    private static DateOnly NthWeekday(int year, int month, DayOfWeek weekday, int ordinal)
    {
        var first = new DateOnly(year, month, 1);
        var firstDistance = ((int)weekday - (int)first.DayOfWeek + 7) % 7;
        if (ordinal > 0) return first.AddDays(firstDistance + (ordinal - 1) * 7);
        var last = first.AddDays(DateTime.DaysInMonth(year, month) - 1);
        var lastDistance = ((int)last.DayOfWeek - (int)weekday + 7) % 7;
        return last.AddDays(-lastDistance + (ordinal + 1) * 7);
    }

    private static void ValidateYear(int year)
    {
        if (year is < 1583 or > 9999) throw new ArgumentOutOfRangeException(nameof(year));
    }

    private static void ValidateState(GermanState state)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
    }
}
