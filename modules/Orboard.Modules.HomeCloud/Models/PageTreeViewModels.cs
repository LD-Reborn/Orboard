using Orboard.Modules.HomeCloud.ContentParts;

namespace Orboard.Modules.HomeCloud.Models;

/// <summary>Ein Knoten der öffentlichen, berechtigungsgefilterten Seitennavigation.</summary>
public sealed record PageNavigationItem(
    string ContentItemId,
    string Title,
    string? Url,
    string? ParentContentItemId,
    int Position,
    int Level,
    bool IsFolder,
    IReadOnlyList<PageNavigationItem> Children,
    string BaseVersion = "");

/// <summary>Ein Eintrag in der Frontend-Seitenverwaltung.</summary>
public sealed record PageManagementItem(
    string ContentItemId,
    string Title,
    string? ParentContentItemId,
    string? ParentTitle,
    string? Path,
    int Position,
    int Level,
    bool IsFolder,
    bool IsPublished,
    bool CanPublish,
    string BaseVersion);

public sealed record PageFolderChoice(string ContentItemId, string Title, int Level);

public sealed class PageTreePickerModel
{
    public IReadOnlyList<PageNavigationItem> Items { get; set; } = [];
    public string? SelectedParentId { get; set; }
    public string? ExcludedContentItemId { get; set; }
}

public class HomeCloudPageEditViewModel
{
    public HomeCloudPagePart Part { get; set; } = new();
    public PageTreePickerModel Tree { get; set; } = new();
    public string ContentItemId { get; set; } = "";
    public int Position { get; set; }
    public bool IsFolder { get; set; }
}

public class PageTreeAdminViewModel
{
    public IReadOnlyList<PageNavigationItem> Items { get; set; } = [];
    public IReadOnlyList<PageManagementItem> Pages { get; set; } = [];
    public IReadOnlyList<PageFolderChoice> ParentChoices { get; set; } = [];
    public string AntiForgeryToken { get; set; } = "";
    public string? Error { get; set; }
    public string? Success { get; set; }
}

public sealed class PageManagerViewModel
{
    public IReadOnlyList<PageManagementItem> Items { get; set; } = [];
    public IReadOnlyList<PageFolderChoice> ParentChoices { get; set; } = [];
    public string AntiForgeryToken { get; set; } = "";
    public string? Error { get; set; }
    public string? Success { get; set; }
}
