using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrchardCore.Admin;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>Orchard-Adminansicht und Verwaltung für den hierarchischen Seiten-Baum.</summary>
[Admin]
[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class CmsPageTreeAdminController(
    PageTreeService pageTree,
    IAntiforgery antiforgery) : Controller
{
    [HttpGet("/Admin/Pages")]
    public async Task<IActionResult> Index(
        string? success, string? error, CancellationToken cancellationToken)
    {
        if (!await pageTree.CanManageAnyAsync(User, cancellationToken))
        {
            return Forbid();
        }
        return await BuildModelAsync(success, error, cancellationToken);
    }

    [HttpPost("/Admin/Pages/create")]
    public async Task<IActionResult> Create(
        [FromForm] string title,
        [FromForm] string? parentContentItemId,
        [FromForm] bool isFolder,
        [FromForm] bool publish,
        CancellationToken cancellationToken)
    {
        try
        {
            using var serviceUpdate = pageTree.BeginServiceUpdate();
            await pageTree.CreateAsync(title, parentContentItemId, isFolder, publish, User, cancellationToken);
            return RedirectToAction(nameof(Index), new { success = "Seite oder Ordner wurde angelegt." });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return await BuildModelAsync(null, exception.Message, cancellationToken);
        }
    }

    [HttpPost("/Admin/Pages/update/{contentItemId}")]
    public async Task<IActionResult> Update(
        string contentItemId,
        [FromForm] string title,
        [FromForm] string? parentContentItemId,
        [FromForm] int position,
        [FromForm] bool isFolder,
        [FromForm] bool publish,
        [FromForm] string? baseVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            using var serviceUpdate = pageTree.BeginServiceUpdate();
            await pageTree.UpdateAsync(contentItemId, title, parentContentItemId, position, isFolder, publish,
                baseVersion, User, cancellationToken);
            return RedirectToAction(nameof(Index), new { success = "Seite wurde gespeichert." });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return await BuildModelAsync(null, exception.Message, cancellationToken);
        }
    }

    [HttpPost("/Admin/Pages/move/{contentItemId}")]
    public async Task<IActionResult> Move(
        string contentItemId,
        [FromForm] string? parentContentItemId,
        [FromForm] int position,
        [FromForm] string? baseVersion,
        [FromForm] string? targetContentItemId,
        [FromForm] string? placement,
        CancellationToken cancellationToken)
    {
        try
        {
            using var serviceUpdate = pageTree.BeginServiceUpdate();
            await pageTree.MoveAsync(contentItemId, parentContentItemId, position, baseVersion, User,
                targetContentItemId, placement, cancellationToken);
            return RedirectToAction(nameof(Index), new { success = "Seite wurde im ContentTree platziert." });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return await BuildModelAsync(null, exception.Message, cancellationToken);
        }
    }

    [HttpPost("/Admin/Pages/delete/{contentItemId}")]
    public async Task<IActionResult> Delete(
        string contentItemId,
        [FromForm] string? baseVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            using var serviceUpdate = pageTree.BeginServiceUpdate();
            await pageTree.DeleteAsync(contentItemId, baseVersion, User, cancellationToken);
            return RedirectToAction(nameof(Index), new { success = "Seite oder Ordner wurde gelöscht." });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return await BuildModelAsync(null, exception.Message, cancellationToken);
        }
    }

    private async Task<IActionResult> BuildModelAsync(
        string? success, string? error, CancellationToken cancellationToken)
    {
        var manager = await pageTree.GetManagerModelAsync(User, error, success, cancellationToken);
        var model = new PageTreeAdminViewModel
        {
            Items = await pageTree.GetAdminTreeAsync(User, cancellationToken: cancellationToken),
            Pages = manager.Items,
            ParentChoices = manager.ParentChoices,
            AntiForgeryToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? "",
            Error = manager.Error,
            Success = manager.Success,
        };
        return View("~/Areas/Orboard.Modules.HomeCloud/Views/CmsPageTreeAdmin/Index.cshtml", model);
    }
}
