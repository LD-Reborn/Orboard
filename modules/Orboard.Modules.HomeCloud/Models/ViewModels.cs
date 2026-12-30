using Microsoft.AspNetCore.Mvc;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Models;

public sealed class DashboardViewModel
{
    public string UserName { get; set; } = "";
    public bool Edit { get; set; }
    public IReadOnlyList<WidgetViewModel> Widgets { get; set; } = [];
    public IReadOnlyList<WidgetDefinition> AvailableWidgets { get; set; } = [];
    public string AntiForgeryToken { get; set; } = "";
    public string? Error { get; set; }
}

/// <summary>Ziel des Postit-Widgets, in dem eine Notiz aus der Liste geöffnet wird.</summary>
public sealed record NoteWidgetTarget(long WidgetId, string? ContentItemId = null);

public sealed class WidgetDefinition
{
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public int W { get; set; }
    public int H { get; set; }
    public string Config { get; set; } = "{}";
    public bool CreateByDefault { get; set; } = true;
}

public sealed class WidgetViewModel
{
    public WidgetInstance Instance { get; set; } = new();
    public string Title { get; set; } = "";
    public int Column => Instance.X + 1;
    public int Row => Instance.Y + 1;
    public bool Edit { get; set; }
    public bool AutoRefresh { get; set; } = true;
    public string Folder { get; set; } = NoteWidgetSettings.DefaultFolder;
    public string? FolderContentItemId { get; set; }
    public string? FolderVersion { get; set; }
    public bool HasCmsFolderBinding { get; set; }
    public NoteWidgetTarget? PostitTarget { get; set; }
    public bool IsNewNote { get; set; }
    public IReadOnlyList<Note> Notes { get; set; } = [];
    public IReadOnlyList<CmsNote> CmsNotes { get; set; } = [];
    public string? CmsNoteId { get; set; }
    public IReadOnlyList<CmsNote> LegacyNotes { get; set; } = [];
    public CmsNote? PostitNote { get; set; }
    public Note? Note { get; set; }
    public string NoteOwnTitle { get; set; } = "";
    public string? NoteHtml { get; set; }
    public IReadOnlyList<CalendarEvent> Events { get; set; } = [];
    public CalendarMonthViewModel? Calendar { get; set; }
    public CalendarSettingsViewModel? CalendarSettings { get; set; }
    public string UserName { get; set; } = "";
    public IReadOnlyList<LinkItem> Links { get; set; } = [];
    public IReadOnlyList<LinkPageChoice> AvailablePages { get; set; } = [];
    public IReadOnlyList<WolDevice> Devices { get; set; } = [];
    public object? Weather { get; set; }
    public WeatherWidgetViewModel? WeatherView { get; set; }
    public StrataWidgetViewModel? Strata { get; set; }
    public string GrafanaUrl { get; set; } = GrafanaWidgetSettings.DefaultUrl;
    public bool GrafanaBorderless { get; set; }
    public object? Files { get; set; }
    public SystemWidgetViewModel? SystemStatus { get; set; }
    public CalendarEvent? Event { get; set; }
    public IReadOnlyList<AppPassword> AppPasswords { get; set; } = [];
    public IReadOnlyList<AssistantAccess> AssistantAccesses { get; set; } = [];
    public string? NewPassword { get; set; }
    public string? NewToken { get; set; }
    public string? Address { get; set; }
    public string? Subscription { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    public Orboard.Modules.HomeCloud.Services.CalendarEventDetails? EventDetails { get; set; }
    public string? Day { get; set; }
    public string? Occurrence { get; set; }
    public string? CmsContentItemId { get; set; }
    public string? ReturnUrl { get; set; }
    public string Path => $"/w/{Instance.Id}";
}

public sealed class LayoutItem
{
    public long Id { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
}

public sealed class FilesWidgetEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public string SizeText { get; set; } = "";
    public bool Protected { get; set; }
}

public sealed class FilesWidgetViewModel
{
    public string Path { get; set; } = "/files";
    public bool Writable { get; set; }
    public IReadOnlyList<FilesWidgetEntry> Entries { get; set; } = [];
    public string? SpaceText { get; set; }
    public int? SpacePercent { get; set; }
    public string? Error { get; set; }
}

public sealed record SystemUsage(long Used = 0, long Total = 0)
{
    public double Percent => Total == 0 ? 0 : 100d * Used / Total;
}

public sealed record SystemDisk(string Name, SystemUsage Usage);

public sealed record SystemSample(
    DateTimeOffset At,
    double Cpu,
    double Temperature,
    bool HasTemperature,
    SystemUsage Ram,
    IReadOnlyList<SystemDisk> Disks);

public sealed class SystemMeter
{
    public string Name { get; set; } = "";
    public int Percent { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class SystemWidgetViewModel
{
    public long InstanceId { get; set; }
    public bool Fresh { get; set; }
    public bool HasTemp { get; set; }
    public int Temp { get; set; }
    public string State { get; set; } = "";
    public int Level { get; set; }
    public int Top { get; set; }
    public int Cpu { get; set; }
    public int Peak { get; set; }
    public string Points { get; set; } = "";
    public List<SystemMeter> Meters { get; } = [];
}

public sealed class NoteInput
{
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Base { get; set; } = "";
    public bool Pinned { get; set; }
    public bool CreateNew { get; set; }
}

public sealed class LinkInput
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string LinkType { get; set; } = "external";
    public string? ContentItemId { get; set; }
    public string Icon { get; set; } = "";
    public bool CheckStatus { get; set; }
}

public sealed class EventInput
{
    public string Title { get; set; } = "";
    public string Location { get; set; } = "";
    public string Description { get; set; } = "";
    public bool AllDay { get; set; }
    [FromForm(Name = "start_date")]
    public DateTime StartDate { get; set; }
    [FromForm(Name = "start_time")]
    public DateTime StartTime { get; set; }
    [FromForm(Name = "end_date")]
    public DateTime EndDate { get; set; }
    [FromForm(Name = "end_time")]
    public DateTime EndTime { get; set; }
    public string Repeat { get; set; } = "never";
    public string RecurrenceRule { get; set; } = "";
    public DateTime? Until { get; set; }
    public string ETag { get; set; } = "";
    public string Day { get; set; } = "";
    public string Key { get; set; } = "";
}
