using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Records;
using OrchardCore.Contents;
using OrchardCore.Title.Models;
using YesSql;
namespace Orboard.Modules.HomeCloud.Services;

public sealed record InternalLinkTarget(string ContentItemId, string Title, string Url);
public sealed record LinkPageChoice(string Id, string Title, string Url);

/// <summary>Liefert Seiten für interne Links und löst deren Orchard-Display-Routen auf.</summary>
public sealed class InternalLinkService(
    IContentManager contentManager,
    YesSql.ISession session,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor,
    LinkGenerator linkGenerator)
{
    public async Task<IReadOnlyList<LinkPageChoice>> GetPageChoicesAsync(
        CancellationToken cancellationToken = default)
    {
        if (httpContextAccessor.HttpContext is null)
        {
            return [];
        }

        var items = await session.Query<ContentItem, ContentItemIndex>(query =>
            query.ContentType == "Page" && query.Published == true).ListAsync(cancellationToken);
        var loaded = await contentManager.LoadAsync(items);
        var choices = new List<LinkPageChoice>();
        foreach (var item in loaded)
        {
            if (!await CanViewAsync(item))
            {
                continue;
            }
            var target = await ResolveTargetAsync(item);
            if (target is not null)
            {
                choices.Add(new LinkPageChoice(target.ContentItemId, target.Title, target.Url));
            }
        }
        return choices.OrderBy(choice => choice.Title, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<InternalLinkTarget?> ResolveAsync(
        string? contentItemId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contentItemId) || httpContextAccessor.HttpContext is null)
        {
            return null;
        }
        var item = await contentManager.GetAsync(contentItemId.Trim(), VersionOptions.Published);
        if (item is null || !string.Equals(item.ContentType, "Page", StringComparison.Ordinal) ||
            !await CanViewAsync(item))
        {
            return null;
        }
        return await ResolveTargetAsync(item);
    }

    private async Task<bool> CanViewAsync(ContentItem item)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal is null)
        {
            return false;
        }
        return await authorizationService.AuthorizeAsync(principal, CommonPermissions.ViewContent, item);
    }

    private async Task<InternalLinkTarget?> ResolveTargetAsync(ContentItem item)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return null;
        }
        var metadata = await contentManager.PopulateAspectAsync<ContentItemMetadata>(item);
        var routeValues = metadata.DisplayRouteValues;
        if (routeValues is null)
        {
            return null;
        }
        var url = linkGenerator.GetPathByRouteValues(httpContext, string.Empty, routeValues) ?? "";
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }
        var title = item.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title)
            ? titlePart.Title
            : item.DisplayText ?? item.ContentItemId;
        return new InternalLinkTarget(item.ContentItemId, title, url);
    }
}
