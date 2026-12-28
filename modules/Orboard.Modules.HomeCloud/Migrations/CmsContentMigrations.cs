using Microsoft.AspNetCore.Routing;
using OrchardCore.Autoroute.Models;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.ContentPreview.Models;
using OrchardCore.ContentPreview.Settings;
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
public sealed class CmsContentMigrations(
    IContentDefinitionManager contentDefinitionManager,
    IContentManager contentManager,
    ISiteService siteService,
    IUserService userService,
    HomeCloudStore store,
    DashboardService dashboard) : DataMigration
{
    public const string DefaultPageId = "homecloud-home-page-000001";
    public const string ColumnContentTypeName = "HomeCloudColumn";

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
    public static readonly string[] PageWidgetContentTypeNames = [.. WidgetContentTypeNames, ColumnContentTypeName];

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

    public static string LegacyTypeFor(string contentType) => contentType switch
    {
        "HomeCloudLinksWidget" => "links",
        "HomeCloudPostitWidget" => "postit",
        "HomeCloudNotesWidget" => "notes",
        "HomeCloudSystemWidget" => "system",
        "HomeCloudWeatherWidget" => "weather",
        "HomeCloudWolWidget" => "wol",
        "HomeCloudCalendarWidget" => "calendar",
        "HomeCloudFilesWidget" => "files",
        "HomeCloudStrataWidget" => "strata",
        "HomeCloudGrafanaWidget" => "grafana",
        _ => "links",
    };

    public async Task<int> CreateAsync()
    {
        await contentDefinitionManager.AlterPartDefinitionAsync(
            nameof(HomeCloudPagePart), part => part.Attachable());
        await contentDefinitionManager.AlterPartDefinitionAsync(
            nameof(HomeCloudWidgetPart), part => part.Attachable());

        await contentDefinitionManager.AlterTypeDefinitionAsync("Page", type => type
            .WithDisplayName("Page")
            .Creatable()
            .Listable()
            .Draftable()
            .Versionable()
            .Securable()
            .WithPart(nameof(TitlePart), part => part.WithPosition("0"))
            .WithPart(nameof(AutoroutePart), part => part
                .WithPosition("1")
                .WithSettings(new AutoroutePartSettings
                {
                    AllowCustomPath = true,
                    Pattern = "{{ Model.ContentItem | display_text | slugify }}",
                    ShowHomepageOption = false,
                }))
            .WithPart(nameof(FlowPart), part => part
                .WithPosition("2")
                .WithSettings(new FlowPartSettings
                {
                    ContainedContentTypes = PageWidgetContentTypeNames,
                }))
            .WithPart(nameof(HomeCloudPagePart), part => part.WithPosition("3"))
            .WithPart(nameof(PreviewPart), part => part
                .WithPosition("4")
                .WithSettings(new PreviewPartSettings { Pattern = "/cms-home" })));

        foreach (var definition in WidgetTypeDefinitions)
        {
            await DefineWidgetTypeAsync(definition.Type, definition.DisplayName);
        }

        if (await contentManager.GetAsync(DefaultPageId, VersionOptions.Latest) is not null)
        {
            return 3;
        }

        var site = await siteService.LoadSiteSettingsAsync();
        var owner = await userService.GetUserAsync("lucretia") as User
            ?? await userService.GetUserByUniqueIdAsync(site.SuperUser) as User;
        if (owner is null)
        {
            throw new InvalidOperationException("Der Dashboard-Besitzer konnte nicht bestimmt werden.");
        }

        var ownerContext = new HomeCloudUserContext(owner.UserId, owner.UserName);
        await dashboard.EnsureDefaultsAsync(ownerContext);
        var instances = await store.ListAsync<WidgetInstance>(owner.UserId, HomeCloudKinds.Widget);
        var widgets = new List<ContentItem>();

        foreach (var instance in instances.OrderBy(item => item.Y).ThenBy(item => item.X).ThenBy(item => item.Id))
        {
            var title = DashboardService.Definition(instance.Type)?.Title ?? instance.Type;
            var widget = await contentManager.NewAsync(ContentTypeFor(instance.Type));
            widget.ContentItemId = $"homecloud-widget-{instance.Id:000000}";
            widget.DisplayText = title;
            widget.Alter<TitlePart>(part => part.Title = title);
            widget.Alter<HomeCloudWidgetPart>(part =>
            {
                part.LegacyWidgetId = instance.Id;
                part.Config = instance.Config;
                part.Height = instance.H;
            });
            widget.Weld(new FlowMetadata { Size = 100 });
            widgets.Add(widget);
        }

        var page = await contentManager.NewAsync("Page");
        page.ContentItemId = DefaultPageId;
        page.DisplayText = "Home";
        page.Alter<TitlePart>(part => part.Title = "Home");
        page.Alter<AutoroutePart>(part =>
        {
            part.Path = "home";
            part.SetHomepage = false;
        });
        page.Alter<HomeCloudPagePart>(part => part.OwnerUserId = owner.UserId);
        page.Alter<FlowPart>(part => part.Widgets = widgets);

        await contentManager.CreateAsync(page, VersionOptions.Published);

        var updatedSite = await siteService.LoadSiteSettingsAsync();
        updatedSite.HomeRoute = new RouteValueDictionary
        {
            ["Area"] = "Orboard.Modules.HomeCloud",
            ["Controller"] = "CmsHome",
            ["Action"] = "Index",
        };
        await siteService.UpdateSiteSettingsAsync(updatedSite);
        return 3;
    }

    public async Task<int> UpdateFrom2Async()
    {
        await contentDefinitionManager.AlterTypeDefinitionAsync("Page", type => type
            .WithPart(nameof(PreviewPart), part => part
                .WithPosition("4")
                .WithSettings(new PreviewPartSettings { Pattern = "/cms-home" })));
        return 3;
    }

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
