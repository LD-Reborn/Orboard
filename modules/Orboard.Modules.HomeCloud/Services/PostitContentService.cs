using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement;
using OrchardCore.Contents;
using OrchardCore.Flows.Models;
using OrchardCore.Markdown.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

public sealed record PostitSaveResult(string BaseVersion, string ContentItemId);
public sealed class PostitConcurrencyException : Exception
{
}

/// <summary>Liest und speichert das singleton Postit direkt im BagPart eines Orchard-Ordners.</summary>
public sealed class PostitContentService(
    NoteContentService noteContent,
    IContentManager contentManager,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor)
{
    public async Task<Note?> GetEditorNoteAsync(
        WidgetInstance instance, HomeCloudUserContext user, bool requireEdit,
        string? noteContentItemId, CancellationToken cancellationToken = default,
        bool createNew = false)
    {
        if (instance.Type != "postit")
        {
            return null;
        }
        var folder = await GetFolderAsync(instance, user, requireEdit, cancellationToken);
        if (folder is null)
        {
            return null;
        }
        var folderName = NoteContentService.GetFolderName(folder);
        var notes = await noteContent.ListNotesAsync(folder, user.Id, cancellationToken);
        var current = createNew
            ? null
            : string.IsNullOrWhiteSpace(noteContentItemId)
                ? notes.OrderByDescending(note => note.UpdatedAt).FirstOrDefault()
                : notes.FirstOrDefault(note => note.ContentItemId == noteContentItemId);
        if (!createNew && current is null && !string.IsNullOrWhiteSpace(noteContentItemId))
        {
            return null;
        }
        if (current is null)
        {
            return new Note
            {
                Title = "Postit",
                Body = "",
                Folder = folderName,
                BaseVersion = GetVersion(folder),
            };
        }
        return new Note
        {
            Title = current.Title,
            Body = current.Markdown,
            Folder = folderName,
            UpdatedAt = current.UpdatedAt ?? DateTimeOffset.UtcNow,
            BaseVersion = GetVersion(folder),
        };
    }

    public async Task<PostitSaveResult> SaveAsync(
        WidgetInstance instance, NoteInput input, HomeCloudUserContext user,
        string? noteContentItemId, CancellationToken cancellationToken = default,
        bool createNew = false)
    {
        if (instance.Type != "postit")
        {
            throw new InvalidOperationException("Das Widget ist kein Postit-Widget.");
        }
        var folder = await GetFolderAsync(instance, user, requireEdit: true, cancellationToken)
            ?? throw new InvalidOperationException("Der Postit-Ordner ist nicht verfügbar.");
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, folder) ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.PublishContent, folder))
        {
            throw new InvalidOperationException("Zum Bearbeiten und Publishen des Postits fehlen Orchard-Berechtigungen.");
        }

        var currentVersion = GetVersion(folder);
        if (!string.IsNullOrWhiteSpace(currentVersion) &&
            (string.IsNullOrWhiteSpace(input.Base) || !string.Equals(input.Base, currentVersion, StringComparison.Ordinal)))
        {
            throw new PostitConcurrencyException();
        }

        input.Title = input.Title?.Trim() ?? "";
        input.Body = input.Body?.Replace("\r\n", "\n") ?? "";
        var title = string.IsNullOrWhiteSpace(input.Title)
            ? NoteText.TitleFromBody(input.Body)
            : input.Title;
        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, "Postit", StringComparison.OrdinalIgnoreCase))
        {
            title = NoteText.TitleFromBody(input.Body);
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            title = "Postit";
        }

        if (!folder.TryGet<BagPart>(out var bag))
        {
            throw new InvalidOperationException("Dem Postit-Ordner fehlt das BagPart.");
        }
        var notes = await noteContent.ListNotesAsync(folder, user.Id, cancellationToken);
        var create = createNew && string.IsNullOrWhiteSpace(noteContentItemId);
        var currentView = create
            ? null
            : string.IsNullOrWhiteSpace(noteContentItemId)
                ? notes.OrderByDescending(note => note.UpdatedAt).FirstOrDefault()
                : notes.FirstOrDefault(note => note.ContentItemId == noteContentItemId);
        if (!create && currentView is null && !string.IsNullOrWhiteSpace(noteContentItemId))
        {
            throw new InvalidOperationException("Die Postit-Notiz wurde nicht gefunden.");
        }
        var current = currentView is null
            ? null
            : bag.ContentItems.FirstOrDefault(item => item.ContentItemId == currentView.ContentItemId);
        if (currentView is not null && current is null)
        {
            throw new InvalidOperationException("Die bestehende Postit-Notiz wurde im BagPart nicht gefunden.");
        }
        ContentItem savedNote;
        if (current is null)
        {
            savedNote = await contentManager.NewAsync(NoteContentTypes.Note);
            savedNote.Owner = user.Id;
            savedNote.DisplayText = title;
            savedNote.ModifiedUtc = DateTime.UtcNow;
            savedNote.Alter<TitlePart>(part => part.Title = title);
            savedNote.Alter<MarkdownBodyPart>(part => part.Markdown = input.Body);
            folder.Alter<BagPart>(bag => bag.ContentItems.Add(savedNote));
        }
        else
        {
            savedNote = current;
            savedNote.DisplayText = title;
            savedNote.ModifiedUtc = DateTime.UtcNow;
            savedNote.Alter<TitlePart>(part => part.Title = title);
            savedNote.Alter<MarkdownBodyPart>(part => part.Markdown = input.Body);
            folder.Alter<BagPart>(bag => bag.ContentItems = bag.ContentItems
                .Select(item => item.ContentItemId == savedNote.ContentItemId ? savedNote : item)
                .ToList());
        }

        await contentManager.UpdateAsync(folder);
        if (!await contentManager.PublishAsync(folder))
        {
            throw new InvalidOperationException("Das Postit konnte nicht veröffentlicht werden.");
        }
        return new PostitSaveResult(GetVersion(folder), savedNote.ContentItemId);
    }

    private static string GetVersion(ContentItem item) =>
        $"{item.ContentItemVersionId}:{item.ModifiedUtc?.Ticks ?? 0}";

    private async Task<ContentItem?> GetFolderAsync(
        WidgetInstance instance, HomeCloudUserContext user, bool requireEdit,
        CancellationToken cancellationToken)
    {
        var contentItemId = NoteWidgetSettings.ReadContentItemId(instance.Config);
        if (contentItemId is null)
        {
            return null;
        }
        var folder = await noteContent.GetOwnedFolderAsync(contentItemId, user.Id, cancellationToken);
        if (folder is null || !requireEdit)
        {
            return folder;
        }
        var principal = httpContextAccessor.HttpContext?.User;
        return principal?.Identity?.IsAuthenticated == true &&
            await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, folder)
            ? folder
            : null;
    }
}
