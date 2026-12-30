using OrchardCore.ContentManagement;

namespace Orboard.Modules.HomeCloud.ContentParts;

/// <summary>Bindet die tenant-globalen CMS-Seite an den Besitzer des HomeCloud-Dashboards.</summary>
public sealed class HomeCloudPagePart : ContentPart
{
    public string OwnerUserId { get; set; } = "";
    public string? ParentContentItemId { get; set; }
    public string? CachedPath { get; set; }
    public int Level { get; set; }
    public int Position { get; set; }
    public bool IsFolder { get; set; }
}
