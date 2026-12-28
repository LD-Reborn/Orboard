using OrchardCore.ContentManagement;

namespace Orboard.Modules.HomeCloud.ContentParts;

/// <summary>
/// CMS-seitige Widget-Einstellungen. Der Typ kommt aus dem ContentType;
/// die Breite kommt aus FlowMetadata.Size, nur die Höhe ist ein eigener Parameter.
/// </summary>
public sealed class HomeCloudWidgetPart : ContentPart
{
    public long LegacyWidgetId { get; set; }
    public string Config { get; set; } = "{}";
    public int Height { get; set; } = 4;
}
