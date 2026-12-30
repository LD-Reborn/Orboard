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
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

[Route("cms-home")]
[Authorize]
public sealed class CmsHomeController(
    IContentManager contentManager,
    IContentManagerSession contentManagerSession,
    IAuthorizationService authorizationService,
    HomeCloudPageRenderer pageRenderer,
    IAntiforgery antiforgery,
    KnowledgeBaseSyncOutboxService outbox,
    PageTreeService pageTree) : Controller
{
    [HttpGet("/home")]
    public Task<IActionResult> Home() => Index();

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var user = HomeCloudUser.Current(User);
        var isPreview = HttpContext.Features.Get<ContentPreviewFeature>()?.Previewing == true;
        var page = isPreview && contentManagerSession.RecallVersionId(-1, out var previewPage)
            ? previewPage
            : await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Published);
        if (page is null)
        {
            return NotFound();
        }

        if (!page.TryGet<HomeCloudPagePart>(out var pagePart) ||
            (!isPreview && !string.Equals(pagePart.OwnerUserId, user.Id, StringComparison.Ordinal)))
        {
            return Forbid();
        }

        var authorized = isPreview
            ? await authorizationService.AuthorizeAsync(User, CommonPermissions.PreviewContent)
            : await authorizationService.AuthorizeAsync(User, CommonPermissions.ViewContent, page);
        if (!authorized)
        {
            return Forbid();
        }

        if (!page.TryGet<FlowPart>(out var flowPart))
        {
            return NotFound();
        }

        var pageTitle = page.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title)
            ? titlePart.Title
            : string.IsNullOrWhiteSpace(page.DisplayText) ? "Homecloud" : page.DisplayText;
        var pendingRemovals = await outbox.CountPendingRemovalsAsync(user.Id, HttpContext.RequestAborted);
        var widgets = await pageRenderer.BuildWidgetsAsync(flowPart, user, HttpContext.RequestAborted);
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        return View("Index", new HomeCloudPageViewModel
        {
            Part = pagePart,
            ContentItemId = page.ContentItemId,
            PageTitle = isPreview ? pageTitle : "Homecloud",
            UserName = user.Name,
            Widgets = widgets,
            NavItems = await pageTree.GetNavigationAsync(User, HttpContext.RequestAborted),
            CanManagePages = User.Identity?.IsAuthenticated == true &&
                await pageTree.CanManageAnyAsync(User, HttpContext.RequestAborted),
            AntiForgeryToken = tokens.RequestToken ?? "",
            Error = pendingRemovals > 0
                ? $"{pendingRemovals} KB-Bereinigungen sind noch ausstehend oder fehlgeschlagen."
                : null,
        });
    }
}
