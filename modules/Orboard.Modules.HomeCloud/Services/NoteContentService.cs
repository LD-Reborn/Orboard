using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Records;
using OrchardCore.Contents;
using OrchardCore.Flows.Models;
using OrchardCore.Markdown.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;
using YesSql;

namespace Orboard.Modules.HomeCloud.Services;

public sealed record NoteFolderChoice(string Value, string Name, bool IsLegacy);
public sealed record CmsNote(
    string ContentItemId, string Title, string Markdown, string Html, DateTimeOffset? UpdatedAt = null);

/// <summary>
/// Liest Besitzer-geschützte und Orchard-authorisierte Orchard-Notizen-Ordner.
/// Die YesSql-Ordner bleiben für alte Widget-Konfigurationen erhalten.
/// </summary>
public sealed class NoteContentService(
    IContentManager contentManager,
    YesSql.ISession session,
    MarkdownService markdown,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor)
{
    public const string LegacyFolderPrefix = "legacy:";
    public const string NewFolderSelection = "new";
    public const string InvalidFolderSelection = "invalid-cms-binding";

    public async Task<IReadOnlyList<NoteFolderChoice>> ListFoldersAsync(
        string userId, CancellationToken cancellationToken = default)
    {
        var items = await session.Query<ContentItem, ContentItemIndex>(query =>
            query.ContentType == NoteContentTypes.NoteFolder && query.Published == true)
            .ListAsync(cancellationToken);
        var loaded = await contentManager.LoadAsync(items);
        var choices = new List<NoteFolderChoice>();
        foreach (var item in loaded)
        {
            if (!IsOwnedBy(item, userId) || !await CanViewAsync(item))
            {
                continue;
            }
            choices.Add(new NoteFolderChoice(item.ContentItemId, GetFolderName(item), IsLegacy: false));
        }
        return choices
            .OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<ContentItem?> GetOwnedFolderAsync(
        string? contentItemId, string userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(contentItemId))
        {
            return null;
        }

        var item = await contentManager.GetAsync(contentItemId.Trim(), VersionOptions.Published);
        return item is not null &&
            string.Equals(item.ContentType, NoteContentTypes.NoteFolder, StringComparison.Ordinal) &&
            IsOwnedBy(item, userId) && await CanViewAsync(item)
            ? item
            : null;
    }

    public async Task<NoteFolderChoice> CreateFolderAsync(
        string? name, string userId, CancellationToken cancellationToken = default)
    {
        var folderName = NoteWidgetSettings.NormalizeFolder(name);
        var existing = (await ListFoldersAsync(userId, cancellationToken))
            .FirstOrDefault(choice => string.Equals(choice.Name, folderName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var folder = await contentManager.NewAsync(NoteContentTypes.NoteFolder);
        folder.Owner = userId;
        folder.DisplayText = folderName;
        folder.Alter<TitlePart>(part => part.Title = folderName);
        folder.Alter<HomeCloudNoteFolderPart>(part => part.OwnerUserId = userId);
        folder.Alter<BagPart>(part => part.ContentItems = []);
        if (!await CanCreateAsync(folder, userId))
        {
            throw new InvalidOperationException("Zum Anlegen und Publishen des Ordners fehlen Orchard-Berechtigungen.");
        }
        if (!await contentManager.CreateAsync(folder, VersionOptions.Published))
        {
            throw new InvalidOperationException("Der Notizen-Ordner konnte nicht angelegt werden.");
        }
        return new NoteFolderChoice(folder.ContentItemId, folderName, IsLegacy: false);
    }

    public async Task<IReadOnlyList<CmsNote>> ListNotesAsync(
        ContentItem folder, string userId, CancellationToken cancellationToken = default)
    {
        if (!IsOwnedBy(folder, userId) || !await CanViewAsync(folder) ||
            !folder.TryGet<BagPart>(out var bagPart))
        {
            return [];
        }

        var notes = new List<CmsNote>();
        foreach (var item in bagPart.ContentItems.Where(item =>
                     string.Equals(item.ContentType, NoteContentTypes.Note, StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Auch enthaltene Notizen sind securable und benötigen ihre eigene
            // Orchard-View-Berechtigung; Owner-Scoping allein reicht nicht.
            if (!IsOwnedBy(item, userId) || !await CanViewAsync(item))
            {
                continue;
            }
            var title = item.TryGet<TitlePart>(out var titlePart) &&
                !string.IsNullOrWhiteSpace(titlePart.Title)
                ? titlePart.Title
                : item.DisplayText;
            var markdownText = item.TryGet<MarkdownBodyPart>(out var bodyPart)
                ? bodyPart.Markdown ?? ""
                : "";
            notes.Add(new CmsNote(item.ContentItemId, title, markdownText,
                markdown.ToHtml(markdownText, makeTasksInteractive: false),
                item.ModifiedUtc is { } modified ? new DateTimeOffset(modified) : null));
        }
        return notes;
    }

    public static string GetFolderName(ContentItem folder)
    {
        var title = folder.TryGet<TitlePart>(out var titlePart) &&
            !string.IsNullOrWhiteSpace(titlePart.Title)
            ? titlePart.Title
            : folder.DisplayText;
        return string.IsNullOrWhiteSpace(title) ? NoteWidgetSettings.DefaultFolder : title;
    }

    public static bool IsOwnedBy(ContentItem item, string userId)
    {
        if (item.TryGet<HomeCloudNoteFolderPart>(out var part) &&
            !string.IsNullOrWhiteSpace(part.OwnerUserId))
        {
            return string.Equals(part.OwnerUserId, userId, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(item.Owner) ||
                 string.Equals(item.Owner, userId, StringComparison.Ordinal));
        }
        return string.Equals(item.Owner, userId, StringComparison.Ordinal);
    }

    private async Task<bool> CanCreateAsync(ContentItem folder, string userId)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        var principalId = principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return principal?.Identity?.IsAuthenticated == true &&
            string.Equals(principalId, userId, StringComparison.Ordinal) &&
            await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, folder) &&
            await authorizationService.AuthorizeAsync(principal, CommonPermissions.PublishContent, folder);
    }

    private async Task<bool> CanViewAsync(ContentItem item)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        return principal?.Identity?.IsAuthenticated == true &&
            await authorizationService.AuthorizeAsync(principal, CommonPermissions.ViewContent, item);
    }
}
