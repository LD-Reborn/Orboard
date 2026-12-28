using OrchardCore.ContentManagement;

namespace Orboard.Modules.HomeCloud.ContentParts;

/// <summary>Bindet einen Orchard-Notizen-Ordner an den Besitzer des HomeCloud-Dashboards.</summary>
public sealed class HomeCloudNoteFolderPart : ContentPart
{
    public string OwnerUserId { get; set; } = "";
    public string KnowledgeBaseUrl { get; set; } = "";
    public string KnowledgeBaseTokenEnv { get; set; } = "";
    public string KnowledgeBaseName { get; set; } = "";
    public bool KnowledgeBaseSync { get; set; }
}
