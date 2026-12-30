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
public sealed class CmsPostitController(
    IContentManager contentManager,
    PostitContentService postitContent,
    WidgetRenderer renderer,
    MarkdownService markdown,
    IAuthorizationService authorizationService) : Controller
{
    [HttpGet("/cms-postit/{contentItemId}")]
    public async Task<IActionResult> Show(string contentItemId, string? noteId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var widget = await FindWidgetAsync(contentItemId, user, cancellationToken);
        if (widget is null)
        {
            return NotFound();
        }
        var model = await renderer.RenderAsync(widget.Value.Instance, user, edit: true,
            cancellationToken, isCms: true);
        model.CmsContentItemId = contentItemId;
        if (!string.IsNullOrWhiteSpace(noteId))
        {
            model.CmsNoteId = noteId;
            model.PostitNote = model.CmsNotes.FirstOrDefault(note => note.ContentItemId == noteId);
            if (model.PostitNote is null)
            {
                return NotFound();
            }
        }
        return PartialView("Widgets/Widget", model);
    }

    [HttpGet("/cms-postit/{contentItemId}/edit")]
    public async Task<IActionResult> Edit(
        string contentItemId, string? noteId, string? returnUrl, CancellationToken cancellationToken,
        bool createNew = false)
    {
        var user = HomeCloudUser.Current(User);
        var widget = await FindWidgetAsync(contentItemId, user, cancellationToken);
        if (widget is null)
        {
            return NotFound();
        }
        var note = await postitContent.GetEditorNoteAsync(widget.Value.Instance, user, requireEdit: true,
            noteId, cancellationToken, createNew);
        if (note is null)
        {
            return Conflict("Der Postit-Ordner ist nicht verfügbar.");
        }

        var model = await renderer.RenderAsync(widget.Value.Instance, user, edit: true, cancellationToken, isCms: true);
        model.CmsContentItemId = contentItemId;
        model.CmsNoteId = createNew ? null : noteId;
        model.IsNewNote = createNew;
        model.ReturnUrl = NormalizeReturnUrl(returnUrl);
        model.Note = note;
        model.NoteHtml = markdown.ToHtml(note.Body, makeTasksInteractive: false);
        return PartialView("Widgets/NoteForm", model);
    }

    [HttpPost("/cms-postit/{contentItemId}")]
    [HttpPost("/cms-postit/{contentItemId}/{noteId}")]
    [HttpPut("/cms-postit/{contentItemId}/{noteId}")]
    public async Task<IActionResult> Save(
        string contentItemId, [FromRoute(Name = "noteId")] string? routeNoteId,
        [FromForm] string? noteId, [FromForm] NoteInput input,
        [FromForm] string? returnUrl, CancellationToken cancellationToken)
    {
        noteId ??= routeNoteId;
        var user = HomeCloudUser.Current(User);
        var widget = await FindWidgetAsync(contentItemId, user, cancellationToken);
        if (widget is null)
        {
            return NotFound();
        }
        try
        {
            var result = await postitContent.SaveAsync(widget.Value.Instance, input, user, noteId, cancellationToken,
                input.CreateNew);
            if (Request.Headers.ContainsKey("HX-Request") || Request.Headers.ContainsKey("X-Requested-With"))
            {
                return Json(new { id = result.ContentItemId, @base = result.BaseVersion });
            }
        }
        catch (PostitConcurrencyException)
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
        return Redirect(NormalizeReturnUrl(returnUrl));
    }

    private string NormalizeReturnUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Url.IsLocalUrl(value) ? value : "/home";

    private async Task<(WidgetInstance Instance, string ContentItemId)?> FindWidgetAsync(
        string contentItemId, HomeCloudUserContext user, CancellationToken cancellationToken)
    {
        var page = await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Published);
        if (page is null || !page.TryGet<HomeCloudPagePart>(out var pagePart) ||
            !string.Equals(pagePart.OwnerUserId, user.Id, StringComparison.Ordinal) ||
            !await authorizationService.AuthorizeAsync(User, CommonPermissions.ViewContent, page) ||
            !page.TryGet<FlowPart>(out var flowPart))
        {
            return null;
        }

        var widget = FindWidget(flowPart, contentItemId);
        if (widget is null || !string.Equals(widget.ContentType, "HomeCloudPostitWidget", StringComparison.Ordinal) ||
            !widget.TryGet<HomeCloudWidgetPart>(out var part))
        {
            return null;
        }
        var instance = new WidgetInstance
        {
            Id = part.LegacyWidgetId,
            Type = "postit",
            Config = part.Config,
            W = 12,
            H = part.Height,
        };
        return (instance, widget.ContentItemId);
    }

    private static ContentItem? FindWidget(FlowPart flow, string contentItemId)
    {
        foreach (var widget in flow.Widgets)
        {
            if (string.Equals(widget.ContentItemId, contentItemId, StringComparison.Ordinal))
            {
                return widget;
            }
            if (string.Equals(widget.ContentType, "HomeCloudPostitWidget", StringComparison.Ordinal) &&
                widget.TryGet<HomeCloudWidgetPart>(out var part) &&
                string.Equals(NoteWidgetSettings.ReadContentItemId(part.Config), contentItemId, StringComparison.Ordinal))
            {
                return widget;
            }
            if (string.Equals(widget.ContentType, CmsContentMigrations.ColumnContentTypeName, StringComparison.Ordinal) &&
                widget.TryGet<FlowPart>(out var column))
            {
                var found = FindWidget(column, contentItemId);
                if (found is not null)
                {
                    return found;
                }
            }
        }
        return null;
    }
}
