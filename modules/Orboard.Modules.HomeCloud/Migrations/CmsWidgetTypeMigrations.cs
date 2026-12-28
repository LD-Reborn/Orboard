using Microsoft.AspNetCore.Routing;
using OrchardCore.Autoroute.Models;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.Data.Migration;
using OrchardCore.Flows.Models;
using OrchardCore.Settings;
using OrchardCore.Title.Models;
using OrchardCore.Users.Models;
using OrchardCore.Users.Services;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.CmsMigrations;

/// <summary>Erstellt die CMS-Seite und migriert die vorhandenen Widget-Instanzen einmalig.</summary>
public sealed class CmsWidgetTypeMigrations(
    IContentDefinitionManager contentDefinitionManager,
    IContentManager contentManager,
    HomeCloudStore store) : DataMigration
{
    public const string DefaultPageId = "homecloud-home-page-000001";

    private static readonly (string Type, string DisplayName)[] WidgetTypeDefinitions =
    [
        ("HomeCloudLinksWidget", "Links"),
        ("HomeCloudPostitWidget", "Postit"),
        ("HomeCloudNotesWidget", "Notizen"),
        ("HomeCloudSystemWidget", "System"),
        ("HomeCloudWeatherWidget", "Wetter"),
        ("HomeCloudWolWidget", "Wake on LAN"),
        ("HomeCloudCalendarWidget", "Kalender"),
        ("HomeCloudFilesWidget", "Dateien"),
        ("HomeCloudStrataWidget", "Strata"),
        ("HomeCloudGrafanaWidget", "Grafana"),
    ];

    public static readonly string[] WidgetContentTypeNames = WidgetTypeDefinitions.Select(item => item.Type).ToArray();

    public static string ContentTypeFor(string widgetType) => widgetType switch
    {
        "links" => "HomeCloudLinksWidget",
        "postit" => "HomeCloudPostitWidget",
        "notes" => "HomeCloudNotesWidget",
        "system" => "HomeCloudSystemWidget",
        "weather" => "HomeCloudWeatherWidget",
        "wol" => "HomeCloudWolWidget",
        "calendar" => "HomeCloudCalendarWidget",
        "files" => "HomeCloudFilesWidget",
        "strata" => "HomeCloudStrataWidget",
        "grafana" => "HomeCloudGrafanaWidget",
        _ => "HomeCloudWidget",
    };

    public async Task<int> CreateAsync()
    {
        foreach (var definition in WidgetTypeDefinitions)
        {
            await DefineWidgetTypeAsync(definition.Type, definition.DisplayName);
        }

        await contentDefinitionManager.AlterTypeDefinitionAsync("Page", type => type
            .WithPart(nameof(FlowPart), part => part
                .WithPosition("2")
                .WithSettings(new FlowPartSettings
                {
                    ContainedContentTypes = CmsContentMigrations.PageWidgetContentTypeNames,
                })));

        var page = await contentManager.GetAsync(DefaultPageId, VersionOptions.Latest);
        if (page is null)
        {
            return 3;
        }

        var pagePart = page.GetOrCreate<HomeCloudPagePart>();
        var flowPart = page.GetOrCreate<FlowPart>();
        var ownerUserId = pagePart.OwnerUserId;
        if (string.IsNullOrWhiteSpace(ownerUserId))
        {
            return 3;
        }

        var instances = (await store.ListAsync<WidgetInstance>(ownerUserId, HomeCloudKinds.Widget))
            .ToDictionary(instance => instance.Id);
        foreach (var widget in flowPart.Widgets)
        {
            var widgetPart = widget.GetOrCreate<HomeCloudWidgetPart>();
            var contentType = widget.ContentType == "HomeCloudWidget"
                ? "HomeCloudWidget"
                : CmsContentMigrations.ContentTypeFor(CmsContentMigrations.LegacyTypeFor(widget.ContentType));
            widget.ContentType = contentType;
            if (instances.TryGetValue(widgetPart.LegacyWidgetId, out var instance))
            {
                widget.Alter<HomeCloudWidgetPart>(part => part.Height = instance.H);
            }
        }

        await contentManager.UpdateAsync(page);
        await contentManager.PublishAsync(page);
        return 3;
    }

    public async Task<int> UpdateFrom2Async() => await CreateAsync();

    private async Task DefineWidgetTypeAsync(string typeName, string displayName)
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
}
