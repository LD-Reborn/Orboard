using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.Data.Migration;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.ContentParts;

namespace Orboard.Modules.HomeCloud.CmsMigrations;

/// <summary>Creates the column container widget and allows it in the Page flow.</summary>
public sealed class CmsColumnMigrations(IContentDefinitionManager contentDefinitionManager) : DataMigration
{
    public async Task<int> CreateAsync()
    {
        await EnsureColumnPartAsync();
        await contentDefinitionManager.AlterTypeDefinitionAsync(CmsContentMigrations.ColumnContentTypeName, type => type
            .WithDisplayName("Spalte")
            .Draftable()
            .Versionable()
            .Securable()
            .Stereotype("Widget")
            .WithPart(nameof(TitlePart), part => part.WithPosition("0"))
            .WithPart(nameof(FlowPart), part => part
                .WithPosition("1")
                .WithSettings(new FlowPartSettings
                {
                    ContainedContentTypes = CmsContentMigrations.WidgetContentTypeNames,
                }))
            .WithPart(nameof(HomeCloudColumnPart), part => part.WithPosition("2")));

        await EnsurePageAllowsColumnsAsync();
        return 2;
    }

    public async Task<int> UpdateFrom1Async()
    {
        await EnsureColumnPartAsync();
        await contentDefinitionManager.AlterTypeDefinitionAsync(CmsContentMigrations.ColumnContentTypeName, type => type
            .WithPart(nameof(HomeCloudColumnPart), part => part.WithPosition("2")));
        return 2;
    }

    private async Task EnsureColumnPartAsync() =>
        await contentDefinitionManager.AlterPartDefinitionAsync(nameof(HomeCloudColumnPart), part => part.Attachable());

    private async Task EnsurePageAllowsColumnsAsync()
    {
        var definition = await contentDefinitionManager.GetTypeDefinitionAsync("Page");
        var flowDefinition = definition?.Parts.FirstOrDefault(part => part.Name == nameof(FlowPart));
        var settings = flowDefinition?.GetSettings<FlowPartSettings>();
        var contained = settings?.ContainedContentTypes ?? [];
        if (contained.Contains(CmsContentMigrations.ColumnContentTypeName, StringComparer.Ordinal))
        {
            return;
        }

        await contentDefinitionManager.AlterTypeDefinitionAsync("Page", type => type
            .WithPart(nameof(FlowPart), part => part.WithSettings(new FlowPartSettings
            {
                ContainedContentTypes = [.. contained, CmsContentMigrations.ColumnContentTypeName],
                CollapseContainedItems = settings?.CollapseContainedItems ?? false,
                DefaultAlignment = settings?.DefaultAlignment,
            })));
    }
}
