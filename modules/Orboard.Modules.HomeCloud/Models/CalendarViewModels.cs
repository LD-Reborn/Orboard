namespace Orboard.Modules.HomeCloud.Models;

public sealed class CalendarMonthViewModel
{
    public string Path { get; set; } = "";
    public string Self { get; set; } = "";
    public string Title { get; set; } = "";
    public string Previous { get; set; } = "";
    public string Next { get; set; } = "";
    public string NewDay { get; set; } = "";
    public bool OtherMonth { get; set; }
    public bool NeedsState { get; set; }
    public IReadOnlyList<CalendarWeekViewModel> Weeks { get; set; } = [];
    public CalendarDayViewModel? Selected { get; set; }
    public string? SelectedTitle { get; set; }
    public IReadOnlyList<CalendarEntryViewModel> Upcoming { get; set; } = [];
    public string? NextHoliday { get; set; }
    public string? NextVacation { get; set; }
}

public sealed class CalendarWeekViewModel
{
    public int Number { get; set; }
    public IReadOnlyList<CalendarDayViewModel> Days { get; set; } = [];
}

public sealed class CalendarDayViewModel
{
    public DateTime Date { get; set; }
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Holiday { get; set; }
    public string? Special { get; set; }
    public string? Vacation { get; set; }
    public bool Outside { get; set; }
    public bool Weekend { get; set; }
    public bool Today { get; set; }
    public bool Selected { get; set; }
    public IReadOnlyList<CalendarEntryViewModel> Entries { get; set; } = [];
    public int More { get; set; }
}

public sealed class CalendarEntryViewModel
{
    public long EventId { get; set; }
    public string Title { get; set; } = "";
    public string? Location { get; set; }
    public string Key { get; set; } = "";
    public string Day { get; set; } = "";
    public string When { get; set; } = "";
    public string? Time { get; set; }
    public bool AllDay { get; set; }
    public bool Recurring { get; set; }
    public bool ShowDay { get; set; }
}

public sealed class CalendarSettingsViewModel
{
    public string Path { get; set; } = "";
    public string State { get; set; } = "";
    public bool Special { get; set; }
    public bool School { get; set; }
    public string? Notice { get; set; }
    public IReadOnlyList<CalendarStateOption> States { get; set; } = [];
}

public sealed class CalendarStateOption
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}
