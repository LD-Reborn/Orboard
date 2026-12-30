using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrchardCore.ContentManagement;
using OrchardCore.Contents;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>Rendert HomeCloud-Pages mit demselben Layout wie die Home-Page.</summary>
public sealed class CmsPageController(
    IContentManager contentManager,
    IAuthorizationService authorizationService,
    HomeCloudPageRenderer pageRenderer,
    IAntiforgery antiforgery,
    KnowledgeBaseSyncOutboxService outbox,
    PageTreeService pageTree) : Controller
{
    public async Task<IActionResult> Display(
        string contentItemId, string? jsonPath, CancellationToken cancellationToken)
    {
        var page = await contentManager.GetAsync(contentItemId, jsonPath);
        if (page is null ||
            !page.TryGet<HomeCloudPagePart>(out var pagePart) ||
            !page.TryGet<FlowPart>(out var flowPart))
        {
            return NotFound();
        }

        if (!await authorizationService.AuthorizeAsync(User, CommonPermissions.ViewContent, page))
        {
            return User.Identity?.IsAuthenticated == true ? Forbid() : Challenge();
        }

        // Öffentliche Pages bleiben öffentlich. Für anonyme Requests wird keine
        // benutzerspezifische YesSql-/Ordnerdaten abgefragt.
        var user = User.Identity?.IsAuthenticated == true
            ? HomeCloudUser.Current(User)
            : new HomeCloudUserContext("", "");
        var pageTitle = page.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title)
            ? titlePart.Title
            : string.IsNullOrWhiteSpace(page.DisplayText) ? "Homecloud" : page.DisplayText;
        var pendingRemovals = await outbox.CountPendingRemovalsAsync(user.Id, cancellationToken);
        var widgets = await pageRenderer.BuildWidgetsAsync(flowPart, user, cancellationToken);
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        return View("~/Areas/Orboard.Modules.HomeCloud/Views/CmsHome/Index.cshtml", new HomeCloudPageViewModel
        {
            Part = pagePart,
            ContentItemId = page.ContentItemId,
            PageTitle = pageTitle,
            UserName = user.Name,
            Widgets = widgets,
            NavItems = await pageTree.GetNavigationAsync(User, cancellationToken),
            CanManagePages = User.Identity?.IsAuthenticated == true &&
                await pageTree.CanManageAnyAsync(User, cancellationToken),
            AntiForgeryToken = tokens.RequestToken ?? "",
            Error = pendingRemovals > 0
                ? $"{pendingRemovals} KB-Bereinigungen sind noch ausstehend oder fehlgeschlagen."
                : null,
        });
    }
}
