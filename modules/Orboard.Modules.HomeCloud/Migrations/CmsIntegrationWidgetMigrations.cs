using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.Data.Migration;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;

namespace Orboard.Modules.HomeCloud.CmsMigrations;

/// <summary>
/// Ergänzt neuere Dashboard-Widget-Typen auch in Installationen, deren ältere
/// Content-Migrationen bereits ausgeführt wurden.
/// </summary>
public sealed class CmsIntegrationWidgetMigrations(
    IContentDefinitionManager contentDefinitionManager) : DataMigration
{
    private static readonly (string Type, string DisplayName)[] WidgetTypes =
    [
        ("HomeCloudStrataWidget", "Strata"),
        ("HomeCloudGrafanaWidget", "Grafana"),
    ];

    public async Task<int> CreateAsync()
    {
        foreach (var (typeName, displayName) in WidgetTypes)
        {
            await contentDefinitionManager.AlterTypeDefinitionAsync(typeName, type => type
                .WithDisplayName(displayName)
                .Draftable()
                .Versionable()
                .Securable()
                .Stereotype("Widget")
                .WithPart(nameof(TitlePart), part => part.WithPosition("0"))
                .WithPart(nameof(HomeCloudWidgetPart), part => part.WithPosition("1")));
        }

        foreach (var (typeName, _) in WidgetTypes)
        {
            await EnsureFlowContainsAsync("Page", typeName);
            await EnsureFlowContainsAsync(CmsContentMigrations.ColumnContentTypeName, typeName);
        }
        return 1;
    }

    private async Task EnsureFlowContainsAsync(string typeName, string widgetType)
    {
        var definition = await contentDefinitionManager.GetTypeDefinitionAsync(typeName);
        if (definition is null)
        {
            return;
        }

        var flowDefinition = definition.Parts.FirstOrDefault(part => part.Name == nameof(FlowPart));
        if (flowDefinition is null)
        {
            return;
        }

        var settings = flowDefinition.GetSettings<FlowPartSettings>();
        var contained = settings?.ContainedContentTypes ?? [];
        if (contained.Contains(widgetType, StringComparer.Ordinal))
        {
            return;
        }

        await contentDefinitionManager.AlterTypeDefinitionAsync(typeName, type => type
            .WithPart(nameof(FlowPart), part => part.WithSettings(new FlowPartSettings
            {
                ContainedContentTypes = [.. contained, widgetType],
                CollapseContainedItems = settings?.CollapseContainedItems ?? false,
                DefaultAlignment = settings?.DefaultAlignment,
            })));
    }
}
