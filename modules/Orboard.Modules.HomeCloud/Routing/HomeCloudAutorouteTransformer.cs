using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrchardCore.Autoroute.Routing;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Routing;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.CmsMigrations;

namespace Orboard.Modules.HomeCloud.Routing;

/// <summary>Leitet nur HomeCloud-Pages an den HomeCloud-Page-Controller um.</summary>
public sealed class HomeCloudAutorouteTransformer : AutorouteTransformer
{
    private readonly string _contentItemIdKey;

    public HomeCloudAutorouteTransformer(
        IAutorouteEntries entries,
        IOptions<AutorouteOptions> options)
        : base(entries, options)
    {
        _contentItemIdKey = options.Value.ContentItemIdKey ?? "contentItemId";
    }

    public override async ValueTask<RouteValueDictionary> TransformAsync(
        HttpContext httpContext, RouteValueDictionary values)
    {
        var result = await base.TransformAsync(httpContext, values);
        if (result is null)
        {
            return null!;
        }

        var contentItemId = result[_contentItemIdKey]?.ToString();
        if (string.IsNullOrWhiteSpace(contentItemId) ||
            string.Equals(contentItemId, CmsContentMigrations.DefaultPageId, StringComparison.Ordinal))
        {
            // /home wird weiterhin von CmsHomeController mit seiner bestehenden
            // Owner- und Authorisierungslogik behandelt.
            return null!;
        }

        var contentManager = httpContext.RequestServices.GetRequiredService<IContentManager>();
        var contentItem = await contentManager.GetAsync(contentItemId, VersionOptions.Latest);
        if (contentItem is null || !contentItem.TryGet<HomeCloudPagePart>(out _))
        {
            // Andere Content-Types bleiben beim ursprünglichen Autoroute-Endpoint.
            return null!;
        }

        return new RouteValueDictionary(result)
        {
            ["Area"] = "Orboard.Modules.HomeCloud",
            ["Controller"] = "CmsPage",
            ["Action"] = "Display",
        };
    }
}
