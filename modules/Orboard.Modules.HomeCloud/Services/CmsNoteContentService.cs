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

public sealed record CmsNoteSaveResult(string BaseVersion, string ContentItemId);
public sealed class CmsNoteConcurrencyException : Exception
{
}

/// <summary>Verwaltet mehrere Notizen direkt im BagPart eines Orchard-Ordners.</summary>
public sealed class CmsNoteContentService(
    NoteContentService noteContent,
    IContentManager contentManager,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor)
{
    public async Task<Note?> GetEditorNoteAsync(
        string folderContentItemId, string? noteContentItemId, HomeCloudUserContext user,
        bool requireEdit, CancellationToken cancellationToken = default)
    {
        var folder = await GetFolderAsync(folderContentItemId, user, requireEdit, cancellationToken);
        if (folder is null)
        {
            return null;
        }
        var folderName = NoteContentService.GetFolderName(folder);
        if (string.IsNullOrWhiteSpace(noteContentItemId))
        {
            return new Note
            {
                Title = "Notiz",
                Body = "",
                Folder = folderName,
                BaseVersion = GetVersion(folder),
            };
        }

        var current = (await noteContent.ListNotesAsync(folder, user.Id, cancellationToken))
            .FirstOrDefault(note => note.ContentItemId == noteContentItemId);
        if (current is null)
        {
            return null;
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

    public async Task<CmsNoteSaveResult> SaveAsync(
        string folderContentItemId, string? noteContentItemId, NoteInput input,
        HomeCloudUserContext user, CancellationToken cancellationToken = default)
    {
        var folder = await GetFolderAsync(folderContentItemId, user, requireEdit: true, cancellationToken)
            ?? throw new InvalidOperationException("Der Notizen-Ordner ist nicht verfügbar.");
        await AuthorizeWriteAsync(folder, publish: true, cancellationToken);
        var currentVersion = GetVersion(folder);
        if (!string.IsNullOrWhiteSpace(currentVersion) &&
            (string.IsNullOrWhiteSpace(input.Base) || !string.Equals(input.Base, currentVersion, StringComparison.Ordinal)))
        {
            throw new CmsNoteConcurrencyException();
        }

        input.Title = input.Title?.Trim() ?? "";
        input.Body = input.Body?.Replace("\r\n", "\n") ?? "";
        var title = string.IsNullOrWhiteSpace(input.Title)
            ? NoteText.TitleFromBody(input.Body)
            : input.Title;
        if (string.IsNullOrWhiteSpace(title))
        {
            title = "Notiz";
        }
        if (!folder.TryGet<BagPart>(out var bag))
        {
            throw new InvalidOperationException("Dem Notizen-Ordner fehlt das BagPart.");
        }

        ContentItem savedNote;
        if (string.IsNullOrWhiteSpace(noteContentItemId))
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
            savedNote = bag.ContentItems.FirstOrDefault(item => item.ContentItemId == noteContentItemId)
                ?? throw new InvalidOperationException("Die Notiz wurde nicht gefunden.");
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
            throw new InvalidOperationException("Die Notiz konnte nicht veröffentlicht werden.");
        }
        return new CmsNoteSaveResult(GetVersion(folder), savedNote.ContentItemId);
    }

    public async Task<CmsNoteSaveResult> DeleteAsync(
        string folderContentItemId, string noteContentItemId, string? expectedBase,
        HomeCloudUserContext user, CancellationToken cancellationToken = default)
    {
        var folder = await GetFolderAsync(folderContentItemId, user, requireEdit: true, cancellationToken)
            ?? throw new InvalidOperationException("Der Notizen-Ordner ist nicht verfügbar.");
        await AuthorizeWriteAsync(folder, publish: true, cancellationToken, delete: true);
        var currentVersion = GetVersion(folder);
        if (!string.IsNullOrWhiteSpace(currentVersion) &&
            (string.IsNullOrWhiteSpace(expectedBase) ||
             !string.Equals(expectedBase, currentVersion, StringComparison.Ordinal)))
        {
            throw new CmsNoteConcurrencyException();
        }
        if (!folder.TryGet<BagPart>(out var bag))
        {
            throw new InvalidOperationException("Dem Notizen-Ordner fehlt das BagPart.");
        }
        if (!bag.ContentItems.Any(item => item.ContentItemId == noteContentItemId))
        {
            throw new InvalidOperationException("Die Notiz wurde nicht gefunden.");
        }
        folder.Alter<BagPart>(bag => bag.ContentItems = bag.ContentItems
            .Where(item => item.ContentItemId != noteContentItemId)
            .ToList());
        await contentManager.UpdateAsync(folder);
        if (!await contentManager.PublishAsync(folder))
        {
            throw new InvalidOperationException("Das Löschen konnte nicht veröffentlicht werden.");
        }
        return new CmsNoteSaveResult(GetVersion(folder), noteContentItemId);
    }

    private async Task<ContentItem?> GetFolderAsync(
        string folderContentItemId, HomeCloudUserContext user, bool requireEdit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderContentItemId))
        {
            return null;
        }
        var folder = await noteContent.GetOwnedFolderAsync(folderContentItemId, user.Id, cancellationToken);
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

    private async Task AuthorizeWriteAsync(
        ContentItem folder, bool publish, CancellationToken cancellationToken, bool delete = false)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, folder) ||
            (delete && !await authorizationService.AuthorizeAsync(principal, CommonPermissions.DeleteContent, folder)) ||
            (publish && !await authorizationService.AuthorizeAsync(principal, CommonPermissions.PublishContent, folder)))
        {
            throw new InvalidOperationException("Zum Verändern des Notizen-Ordners fehlen Orchard-Berechtigungen.");
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static string GetVersion(ContentItem item) =>
        $"{item.ContentItemVersionId}:{item.ModifiedUtc?.Ticks ?? 0}";
}
