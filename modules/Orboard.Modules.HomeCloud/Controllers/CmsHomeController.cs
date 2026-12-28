using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OrchardCore.ContentManagement;
using OrchardCore.ContentPreview;
using OrchardCore.Contents;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

[Route("cms-home")]
[Authorize]
public sealed class CmsHomeController(
    IContentManager contentManager,
    IAuthorizationService authorizationService,
    HomeCloudStore store,
    WidgetRenderer renderer,
    IAntiforgery antiforgery,
    KnowledgeBaseSyncOutboxService outbox) : Controller
{
    [HttpGet("/home")]
    public Task<IActionResult> Home() => Index();

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var user = HomeCloudUser.Current(User);
        var isPreview = HttpContext.Features.Get<ContentPreviewFeature>()?.Previewing == true;
        var page = await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Published);
        if (page is null)
        {
            return NotFound();
        }

        if (!page.TryGet<HomeCloudPagePart>(out var pagePart) ||
            (!isPreview && !string.Equals(pagePart.OwnerUserId, user.Id, StringComparison.Ordinal)))
        {
            return Forbid();
        }

        if (!await authorizationService.AuthorizeAsync(User, CommonPermissions.ViewContent, page))
        {
            return Forbid();
        }

        if (!page.TryGet<FlowPart>(out var flowPart))
        {
            return NotFound();
        }

        var pendingRemovals = await outbox.CountPendingRemovalsAsync(user.Id, HttpContext.RequestAborted);
        var widgets = await BuildWidgetsAsync(flowPart, user, HttpContext.RequestAborted);
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        return View("Index", new HomeCloudPageViewModel
        {
            Part = pagePart,
            UserName = user.Name,
            Widgets = widgets,
            AntiForgeryToken = tokens.RequestToken ?? "",
            Error = pendingRemovals > 0
                ? $"{pendingRemovals} KB-Bereinigungen sind noch ausstehend oder fehlgeschlagen."
                : null,
        });
    }

    private async Task<IReadOnlyList<HomeCloudWidgetViewModel>> BuildWidgetsAsync(
        FlowPart flowPart, HomeCloudUserContext user, CancellationToken cancellationToken)
    {
        var widgets = new List<HomeCloudWidgetViewModel>();
        // Spalten bilden eigene Grid-Bereiche und stehen vor freien Widgets.
        // OrderBy ist stabil: Innerhalb beider Gruppen bleibt die CMS-Reihenfolge.
        var orderedWidgets = flowPart.Widgets
            .OrderBy(widget => widget.ContentType == CmsContentMigrations.ColumnContentTypeName ? 0 : 1);
        foreach (var widget in orderedWidgets)
        {
            var size = widget.TryGet<FlowMetadata>(out var flowMetadata) ? flowMetadata.Size : 100;
            if (widget.ContentType == CmsContentMigrations.ColumnContentTypeName)
            {
                widget.TryGet<HomeCloudColumnPart>(out var columnPart);
                if (!widget.TryGet<FlowPart>(out var columnFlow))
                {
                    continue;
                }

                var children = await BuildWidgetsAsync(columnFlow, user, cancellationToken);
                var title = widget.TryGet<TitlePart>(out var columnTitle) && !string.IsNullOrWhiteSpace(columnTitle.Title)
                    ? columnTitle.Title
                    : widget.DisplayText;
                widgets.Add(new HomeCloudWidgetViewModel
                {
                    ContentItemId = widget.ContentItemId,
                    IsColumn = true,
                    Hidden = columnPart?.Hidden == true,
                    Children = children,
                    Widget = new WidgetViewModel
                    {
                        Title = title,
                        Instance = new WidgetInstance { Type = "column" },
                    },
                    WidthColumns = HomeCloudWidgetViewModel.ColumnsForSize(size),
                    Height = columnPart is { Height: > 0 } ? columnPart.Height : ColumnHeight(children),
                });
                continue;
            }

            if (!widget.TryGet<HomeCloudWidgetPart>(out var widgetPart))
            {
                continue;
            }

            var legacyType = CmsContentMigrations.LegacyTypeFor(widget.ContentType);
            var instance = await store.GetAsync<WidgetInstance>(
                widgetPart.LegacyWidgetId, user.Id, HomeCloudKinds.Widget, cancellationToken);
            instance ??= new WidgetInstance
            {
                Id = widgetPart.LegacyWidgetId,
                Type = legacyType,
                Config = widgetPart.Config,
                W = 12,
                H = widgetPart.Height,
            };
            instance.Type = legacyType;
            instance.Config = widgetPart.Config;

            var rendered = await renderer.RenderAsync(instance, user,
                edit: instance.Type is "notes" or "postit", cancellationToken, isCms: true);
            rendered.CmsContentItemId = widget.ContentItemId;
            if (widget.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title))
            {
                rendered.Title = titlePart.Title;
            }
            else
            {
                rendered.Title = widget.DisplayText;
            }

            widgets.Add(new HomeCloudWidgetViewModel
            {
                ContentItemId = widget.ContentItemId,
                Part = widgetPart,
                Widget = rendered,
                WidthColumns = HomeCloudWidgetViewModel.ColumnsForSize(size),
                Height = widgetPart.Height > 0 ? widgetPart.Height : 4,
            });
        }
        return widgets;
    }

    private static int ColumnHeight(IReadOnlyList<HomeCloudWidgetViewModel> children) =>
        children.Count == 0 ? 4 : Math.Max(4, children.Sum(child => child.Height));
}
