using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Handlers;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.ContentParts;

/// <summary>Verwaltet Owner und hierarchische Pfade der HomeCloud-Pages.</summary>
public sealed class HomeCloudPagePartHandler(
    IHttpContextAccessor httpContextAccessor,
    PageTreeService pageTree) : ContentPartHandler<HomeCloudPagePart>
{
    public override Task InitializingAsync(
        InitializingContentContext context, HomeCloudPagePart part)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.User.Identity?.IsAuthenticated == true)
        {
            var userId = HomeCloudUser.Current(httpContext.User).Id;
            if (string.IsNullOrWhiteSpace(part.OwnerUserId))
            {
                part.OwnerUserId = userId;
            }
            if (string.IsNullOrWhiteSpace(context.ContentItem.Owner))
            {
                context.ContentItem.Owner = userId;
            }
        }
        return Task.CompletedTask;
    }

    public override async Task CreatingAsync(
        CreateContentContext context, HomeCloudPagePart part)
    {
        if (pageTree.IsServiceUpdate || IsDefault(context.ContentItem))
        {
            return;
        }
        await pageTree.PrepareAdminItemAsync(context.ContentItem, part, CancellationToken);
    }

    public override async Task UpdatingAsync(
        UpdateContentContext context, HomeCloudPagePart part)
    {
        if (pageTree.IsServiceUpdate)
        {
            return;
        }
        await pageTree.PrepareAdminItemAsync(context.ContentItem, part, CancellationToken);
    }

    public override async Task UpdatedAsync(
        UpdateContentContext context, HomeCloudPagePart part)
    {
        if (pageTree.IsServiceUpdate)
        {
            return;
        }
        await pageTree.RepathDescendantsAsync(context.ContentItem, CancellationToken);
        if (IsPlacementUpdate)
        {
            await pageTree.ReorderAfterUpdateAsync(
                context.ContentItem,
                httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(),
                CancellationToken);
        }
    }

    private bool IsPlacementUpdate
    {
        get
        {
            var request = httpContextAccessor.HttpContext?.Request;
            return request?.HasFormContentType == true &&
                string.Equals(request.Form["PageTreePlacement"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }
    }

    public override async Task RemovingAsync(
        RemoveContentContext context, HomeCloudPagePart part)
    {
        if (pageTree.IsServiceUpdate || IsDefault(context.ContentItem))
        {
            return;
        }
        if (await pageTree.HasChildrenAsync(context.ContentItem, CancellationToken))
        {
            throw new InvalidOperationException(
                "Der Ordner enthält Unterelemente. Bitte löschen Sie diese zuerst oder nutzen Sie die rekursive Frontend-Verwaltung.");
        }
    }

    private static bool IsDefault(ContentItem item) =>
        string.Equals(item.ContentItemId, CmsContentMigrations.DefaultPageId, StringComparison.Ordinal);

    private CancellationToken CancellationToken =>
        httpContextAccessor.HttpContext?.RequestAborted ?? System.Threading.CancellationToken.None;
}
