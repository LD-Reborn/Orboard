using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.Data.Migration;
using OrchardCore.Flows.Models;
using OrchardCore.Markdown.Models;
using OrchardCore.Markdown.Settings;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.CmsMigrations;

/// <summary>Legt die Orchard-Grundstruktur für Notizen-Ordner und Markdown-Notizen an.</summary>
public sealed class CmsNoteContentMigrations(
    IContentDefinitionManager contentDefinitionManager) : DataMigration
{
    public async Task<int> CreateAsync()
    {
        await contentDefinitionManager.AlterPartDefinitionAsync(
            nameof(HomeCloudNoteFolderPart), part => part.Attachable());

        await contentDefinitionManager.AlterTypeDefinitionAsync(NoteContentTypes.Note, type => type
            .WithDisplayName("Notiz")
            .Creatable()
            .Listable()
            .Draftable()
            .Versionable()
            .Securable()
            .WithPart(nameof(TitlePart), part => part.WithPosition("0"))
            .WithPart(nameof(MarkdownBodyPart), part => part
                .WithPosition("1")
                .WithSettings(new MarkdownBodyPartSettings
                {
                    SanitizeHtml = true,
                    RenderLiquid = false,
                })));

        await contentDefinitionManager.AlterTypeDefinitionAsync(NoteContentTypes.NoteFolder, type => type
            .WithDisplayName("Notizen-Ordner")
            .Creatable()
            .Listable()
            .Draftable()
            .Versionable()
            .Securable()
            .WithPart(nameof(TitlePart), part => part.WithPosition("0"))
            .WithPart(nameof(HomeCloudNoteFolderPart), part => part.WithPosition("1"))
            .WithPart(nameof(BagPart), part => part
                .WithPosition("2")
                .WithSettings(new BagPartSettings
                {
                    ContainedContentTypes = [NoteContentTypes.Note],
                    DisplayType = "Detail",
                    CollapseContainedItems = false,
                })));

        return 1;
    }
}
