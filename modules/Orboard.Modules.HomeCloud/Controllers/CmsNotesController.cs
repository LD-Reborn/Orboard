using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrchardCore.ContentManagement;
using OrchardCore.Contents;
using OrchardCore.Flows.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class CmsNotesController(
    IContentManager contentManager,
    CmsNoteContentService noteContent,
    WidgetRenderer renderer,
    MarkdownService markdown,
    IAuthorizationService authorizationService) : Controller
{
    [HttpGet("/cms-notes/{folderContentItemId}")]
    public async Task<IActionResult> Show(string folderContentItemId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await FindWidgetAsync(folderContentItemId, user, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        var model = await renderer.RenderAsync(instance, user, edit: true, cancellationToken, isCms: true);
        model.ReturnUrl = Request.Path.Value ?? "/home";
        await SetPostitTargetAsync(model, cancellationToken);
        return PartialView("Widgets/Widget", model);
    }

    [HttpGet("/cms-notes/{folderContentItemId}/new")]
    public async Task<IActionResult> New(
        string folderContentItemId, string? returnUrl, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await FindWidgetAsync(folderContentItemId, user, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        var note = await noteContent.GetEditorNoteAsync(folderContentItemId, null, user, requireEdit: true,
            cancellationToken);
        if (note is null)
        {
            return Conflict("Der Notizen-Ordner ist nicht verfügbar.");
        }
        var model = await renderer.RenderAsync(instance, user, edit: true, cancellationToken, isCms: true);
        model.ReturnUrl = NormalizeReturnUrl(returnUrl);
        model.Note = note;
        model.NoteHtml = markdown.ToHtml(note.Body, makeTasksInteractive: false);
        return PartialView("Widgets/NoteForm", model);
    }

    [HttpGet("/cms-notes/{folderContentItemId}/{noteContentItemId}/edit")]
    public async Task<IActionResult> Edit(
        string folderContentItemId, string noteContentItemId, string? returnUrl,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await FindWidgetAsync(folderContentItemId, user, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        var note = await noteContent.GetEditorNoteAsync(folderContentItemId, noteContentItemId, user,
            requireEdit: true, cancellationToken);
        if (note is null)
        {
            return NotFound();
        }
        var model = await renderer.RenderAsync(instance, user, edit: true, cancellationToken, isCms: true);
        model.CmsNoteId = noteContentItemId;
        model.ReturnUrl = NormalizeReturnUrl(returnUrl);
        model.Note = note;
        model.NoteHtml = markdown.ToHtml(note.Body, makeTasksInteractive: false);
        return PartialView("Widgets/NoteForm", model);
    }

    [HttpPost("/cms-notes/{folderContentItemId}")]
    public async Task<IActionResult> Create(
        string folderContentItemId, [FromForm] NoteInput input, [FromForm] string? returnUrl,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await FindWidgetAsync(folderContentItemId, user, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        try
        {
            var result = await noteContent.SaveAsync(folderContentItemId, null, input, user, cancellationToken);
            if (Request.Headers.ContainsKey("HX-Request") || Request.Headers.ContainsKey("X-Requested-With"))
            {
                return Json(new { id = result.ContentItemId, @base = result.BaseVersion });
            }
            return Redirect(NormalizeReturnUrl(returnUrl));
        }
        catch (CmsNoteConcurrencyException)
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        catch (YesSql.ConcurrencyException)
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(exception.Message);
        }
    }

    [HttpPut("/cms-notes/{folderContentItemId}/{noteContentItemId}")]
    [HttpPost("/cms-notes/{folderContentItemId}/{noteContentItemId}")]
    public async Task<IActionResult> Update(
        string folderContentItemId, string noteContentItemId, [FromForm] NoteInput input,
        [FromForm] string? returnUrl, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await FindWidgetAsync(folderContentItemId, user, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        try
        {
            var result = await noteContent.SaveAsync(folderContentItemId, noteContentItemId, input, user,
                cancellationToken);
            if (Request.Headers.ContainsKey("HX-Request") || Request.Headers.ContainsKey("X-Requested-With"))
            {
                return Json(new { id = result.ContentItemId, @base = result.BaseVersion });
            }
            return Redirect(NormalizeReturnUrl(returnUrl));
        }
        catch (CmsNoteConcurrencyException)
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        catch (YesSql.ConcurrencyException)
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(exception.Message);
        }
    }

    [HttpDelete("/cms-notes/{folderContentItemId}/{noteContentItemId}")]
    [HttpPost("/cms-notes/{folderContentItemId}/{noteContentItemId}/delete")]
    public async Task<IActionResult> Delete(
        string folderContentItemId, string noteContentItemId,
        [FromForm(Name = "base")] string? baseVersion, [FromForm] string? returnUrl,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await FindWidgetAsync(folderContentItemId, user, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        try
        {
            await noteContent.DeleteAsync(folderContentItemId, noteContentItemId, baseVersion, user,
                cancellationToken);
            if (Request.Headers.ContainsKey("HX-Request") || Request.Headers.ContainsKey("X-Requested-With"))
            {
                return Json(new { success = true });
            }
            return Redirect(NormalizeReturnUrl(returnUrl));
        }
        catch (CmsNoteConcurrencyException)
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        catch (YesSql.ConcurrencyException)
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(exception.Message);
        }
    }

    private string NormalizeReturnUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Url.IsLocalUrl(value) ? value : "/home";

    private async Task SetPostitTargetAsync(WidgetViewModel model, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model.FolderContentItemId))
        {
            return;
        }
        var page = await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Published);
        if (page is null || !page.TryGet<FlowPart>(out var flowPart))
        {
            return;
        }
        foreach (var widget in FindWidgets(flowPart))
        {
            if (!string.Equals(widget.ContentType, "HomeCloudPostitWidget", StringComparison.Ordinal) ||
                !widget.TryGet<HomeCloudWidgetPart>(out var part) ||
                !string.Equals(NoteWidgetSettings.ReadContentItemId(part.Config), model.FolderContentItemId,
                    StringComparison.Ordinal))
            {
                continue;
            }
            model.PostitTarget = new NoteWidgetTarget(part.LegacyWidgetId, widget.ContentItemId);
            return;
        }
    }

    private async Task<WidgetInstance?> FindWidgetAsync(
        string folderContentItemId, HomeCloudUserContext user, CancellationToken cancellationToken)
    {
        var page = await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Published);
        if (page is null || !page.TryGet<HomeCloudPagePart>(out var pagePart) ||
            !string.Equals(pagePart.OwnerUserId, user.Id, StringComparison.Ordinal) ||
            !await authorizationService.AuthorizeAsync(User, CommonPermissions.ViewContent, page) ||
            !page.TryGet<FlowPart>(out var flowPart))
        {
            return null;
        }

        foreach (var widget in FindWidgets(flowPart))
        {
            if (!string.Equals(widget.ContentType, "HomeCloudNotesWidget", StringComparison.Ordinal) ||
                !widget.TryGet<HomeCloudWidgetPart>(out var part) ||
                !string.Equals(NoteWidgetSettings.ReadContentItemId(part.Config), folderContentItemId,
                    StringComparison.Ordinal))
            {
                continue;
            }
            return new WidgetInstance
            {
                Id = part.LegacyWidgetId,
                Type = "notes",
                Config = part.Config,
                W = 12,
                H = part.Height,
            };
        }
        return null;
    }

    private static IEnumerable<ContentItem> FindWidgets(FlowPart flow)
    {
        foreach (var widget in flow.Widgets)
        {
            yield return widget;
            if (string.Equals(widget.ContentType, CmsContentMigrations.ColumnContentTypeName,
                    StringComparison.Ordinal) && widget.TryGet<FlowPart>(out var column))
            {
                foreach (var child in FindWidgets(column))
                {
                    yield return child;
                }
            }
        }
    }
}
