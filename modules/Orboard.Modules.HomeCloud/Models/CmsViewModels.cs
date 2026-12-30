using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Controllers;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Models;

public class HomeCloudWidgetViewModel
{
    public HomeCloudWidgetPart Part { get; set; } = new();
    public WidgetViewModel Widget { get; set; } = new();
    public string ContentItemId { get; set; } = "";
    public bool IsColumn { get; set; }
    public bool Hidden { get; set; }
    public IReadOnlyList<HomeCloudWidgetViewModel> Children { get; set; } = [];
    public int WidthColumns { get; set; } = 12;
    public int Height { get; set; } = 4;

    public static int ColumnsForSize(int sizePercent) =>
        Math.Clamp((int)Math.Round(sizePercent * 12 / 100.0), 1, 12);
}

public class HomeCloudWidgetEditViewModel
{
    public string ContentItemId { get; set; } = "";
    public long LegacyWidgetId { get; set; }
    public string LegacyType { get; set; } = "";
    public string Config { get; set; } = "{}";
    public string AntiForgeryToken { get; set; } = "";
    public string? WolDevicesJson { get; set; }
    public string? LinksJson { get; set; }
    public string Folder { get; set; } = NoteWidgetSettings.DefaultFolder;
    public string FolderSelection { get; set; } = "";
    public string? FolderBindingError { get; set; }
    public string? NewFolderName { get; set; }
    public IReadOnlyList<NoteFolderChoice> FolderChoices { get; set; } = [];
    public int Height { get; set; } = 4;
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? Location { get; set; }
    public string GrafanaUrl { get; set; } = GrafanaWidgetSettings.DefaultUrl;
    public bool GrafanaBorderless { get; set; }
    public string Query { get; set; } = "";
    public IReadOnlyList<WeatherPlaceChoice> Results { get; set; } = [];
    public string? State { get; set; }
    public bool Special { get; set; }
    public bool School { get; set; }
    public IReadOnlyList<CalendarStateOption> States { get; set; } = [];
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class HomeCloudColumnEditViewModel
{
    public int Height { get; set; }
    public bool Visible { get; set; } = true;
}

public class HomeCloudNoteFolderEditViewModel
{
    public bool CanManageKnowledgeBase { get; set; }
    public string? KnowledgeBaseSyncError { get; set; }
    public int KnowledgeBasePendingOperations { get; set; }
    public string KnowledgeBaseUrl { get; set; } = "";
    public string KnowledgeBaseTokenEnv { get; set; } = "";
    public string KnowledgeBaseName { get; set; } = "";
    public bool KnowledgeBaseSync { get; set; }
}

public class HomeCloudPageViewModel
{
    public HomeCloudPagePart Part { get; set; } = new();
    public string ContentItemId { get; set; } = "";
    public string PageTitle { get; set; } = "Homecloud";
    public string UserName { get; set; } = "";
    public IReadOnlyList<HomeCloudWidgetViewModel> Widgets { get; set; } = [];
    public IReadOnlyList<PageNavigationItem> NavItems { get; set; } = [];
    public bool CanManagePages { get; set; }
    public string AntiForgeryToken { get; set; } = "";
    public string? Error { get; set; }
}
