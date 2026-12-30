using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OrchardCore.Autoroute.Models;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Records;
using OrchardCore.Contents;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Models;
using YesSql;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Verwaltet die hierarchischen HomeCloud-Pages und ihre berechtigungsgefilterte Navigation.</summary>
public sealed class PageTreeService(
    IContentManager contentManager,
    YesSql.ISession session,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor,
    LinkGenerator linkGenerator)
{
    private static readonly AsyncLocal<int> ServiceUpdateDepth = new();

    public bool IsServiceUpdate => ServiceUpdateDepth.Value > 0;

    public IDisposable BeginServiceUpdate()
    {
        var previous = ServiceUpdateDepth.Value;
        ServiceUpdateDepth.Value = previous + 1;
        return new ServiceUpdateScope(() => ServiceUpdateDepth.Value = previous);
    }

    public async Task<IReadOnlyList<PageNavigationItem>> GetNavigationAsync(
        ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        if (user is null || httpContextAccessor.HttpContext is null)
        {
            return [];
        }

        var items = await GetPagesAsync(publishedOnly: true, cancellationToken);
        var map = items.ToDictionary(item => item.ContentItemId, StringComparer.Ordinal);
        var roots = items
            .Where(item => GetParentId(item) is null)
            .ToList();
        var navigation = new List<PageNavigationItem>();
        foreach (var root in roots)
        {
            var node = await BuildNavigationNodeAsync(root, map, user, new HashSet<string>(StringComparer.Ordinal),
                cancellationToken);
            if (node is not null)
            {
                navigation.Add(node);
            }
        }
        return navigation
            .OrderBy(item => item.ContentItemId == CmsContentMigrations.DefaultPageId ? 0 : 1)
            .ThenBy(item => item.Position)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<PageNavigationItem>> GetAdminTreeAsync(
        ClaimsPrincipal user, string? excludedContentItemId = null,
        CancellationToken cancellationToken = default)
    {
        if (user is null)
        {
            return [];
        }
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(item => item.ContentItemId, StringComparer.Ordinal);
        var navigation = new List<PageNavigationItem>();
        foreach (var root in items.Where(item => GetParentId(item) is null))
        {
            var node = await BuildAdminNodeAsync(root, map, user, excludedContentItemId,
                new HashSet<string>(StringComparer.Ordinal), cancellationToken);
            if (node is not null)
            {
                navigation.Add(node);
            }
        }
        return navigation
            .OrderBy(item => item.Position)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<bool> CanManageAnyAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        if (user is null)
        {
            return false;
        }
        foreach (var item in await GetPagesAsync(publishedOnly: false, cancellationToken))
        {
            if (await CanEditAsync(user, item))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<PageManagerViewModel> GetManagerModelAsync(
        ClaimsPrincipal user, string? error = null, string? success = null,
        CancellationToken cancellationToken = default)
    {
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(item => item.ContentItemId, StringComparer.Ordinal);
        var managementItems = new List<PageManagementItem>();
        var parentChoices = new List<PageFolderChoice>();
        foreach (var item in items)
        {
            if (item.ContentItemId == CmsContentMigrations.DefaultPageId ||
                !await CanEditAsync(user, item))
            {
                continue;
            }
            var part = GetPart(item);
            var parentId = GetParentId(item);
            var parent = parentId is not null && map.TryGetValue(parentId, out var parentItem) ? parentItem : null;
            var hasChildren = items.Any(candidate => GetParentId(candidate) == item.ContentItemId);
            var isFolder = part.IsFolder || hasChildren;
            managementItems.Add(new PageManagementItem(
                item.ContentItemId,
                GetTitle(item),
                parentId,
                parent is null ? null : GetTitle(parent),
                GetAutoroutePath(item),
                part.Position,
                GetDepth(item, map, new HashSet<string>(StringComparer.Ordinal)),
                isFolder,
                item.Published,
                await CanPublishAsync(user, item),
                GetVersion(item)));
            if (item.ContentItemId != CmsContentMigrations.DefaultPageId)
            {
                parentChoices.Add(new PageFolderChoice(item.ContentItemId, GetTitle(item), part.Level));
            }
        }
        return new PageManagerViewModel
        {
            Items = managementItems
                .OrderBy(item => item.Level)
                .ThenBy(item => item.Position)
                .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ParentChoices = parentChoices
                .OrderBy(choice => choice.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            Error = error,
            Success = success,
        };
    }

    public async Task<ContentItem> CreateAsync(
        string title, string? parentContentItemId, bool isFolder, bool publish,
        ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        title = title?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Bitte einen Titel angeben.");
        }
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(item => item.ContentItemId, StringComparer.Ordinal);
        var parent = string.IsNullOrWhiteSpace(parentContentItemId)
            ? null
            : map.GetValueOrDefault(parentContentItemId);
        if (!string.IsNullOrWhiteSpace(parentContentItemId) && parent is null)
        {
            throw new ArgumentException("Der übergeordnete Ordner wurde nicht gefunden.");
        }
        var securityItem = parent ?? map.GetValueOrDefault(CmsContentMigrations.DefaultPageId);
        if (securityItem is null || !await CanEditAsync(user, securityItem))
        {
            throw new UnauthorizedAccessException("Zum Anlegen fehlt die Bearbeitungsberechtigung.");
        }
        if (publish && !await CanPublishAsync(user, securityItem))
        {
            throw new UnauthorizedAccessException("Zum Veröffentlichen fehlt die Berechtigung.");
        }

        var item = await contentManager.NewAsync("Page");
        var userId = HomeCloudUser.Current(user).Id;
        item.Owner = userId;
        item.DisplayText = title;
        item.Alter<TitlePart>(part => part.Title = title);
        var position = NextPosition(items, parent?.ContentItemId);
        item.Alter<HomeCloudPagePart>(part =>
        {
            part.OwnerUserId = userId;
            part.ParentContentItemId = parent?.ContentItemId;
            part.Position = position;
            part.IsFolder = isFolder;
            part.CachedPath = GetCreateTreePath(item, parent, map);
            part.Level = parent is null ? 0 : GetDepth(parent, map, new HashSet<string>(StringComparer.Ordinal)) + 1;
        });
        item.Alter<AutoroutePart>(part =>
        {
            part.Path = GetUniqueAutoroutePath(title, parent, items, exclude: null);
            part.SetHomepage = false;
        });

        if (!await contentManager.CreateAsync(item, VersionOptions.Draft))
        {
            throw new InvalidOperationException("Die Seite konnte nicht angelegt werden.");
        }
        if (publish && !await contentManager.PublishAsync(item))
        {
            throw new InvalidOperationException("Die Seite konnte nicht veröffentlicht werden.");
        }
        if (parent is not null)
        {
            parent.Alter<HomeCloudPagePart>(part => part.IsFolder = true);
            await contentManager.UpdateAsync(parent);
            if (publish && await CanPublishAsync(user, parent))
            {
                await contentManager.PublishAsync(parent);
            }
        }
        return item;
    }

    public async Task UpdateAsync(
        string contentItemId, string title, string? parentContentItemId, int position,
        bool isFolder, bool publish, string? baseVersion,
        ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        title = title?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Bitte einen Titel angeben.");
        }
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(item => item.ContentItemId, StringComparer.Ordinal);
        var item = map.GetValueOrDefault(contentItemId)
            ?? throw new ArgumentException("Die Seite wurde nicht gefunden.");
        EnsureVersion(item, baseVersion);
        if (!await CanEditAsync(user, item))
        {
            throw new UnauthorizedAccessException("Zum Bearbeiten fehlt die Berechtigung.");
        }
        var parent = string.IsNullOrWhiteSpace(parentContentItemId)
            ? null
            : map.GetValueOrDefault(parentContentItemId);
        if (!string.IsNullOrWhiteSpace(parentContentItemId) && parent is null)
        {
            throw new ArgumentException("Der neue übergeordnete Ordner wurde nicht gefunden.");
        }
        if (parent?.ContentItemId == item.ContentItemId || IsDescendant(items, item.ContentItemId, parent?.ContentItemId))
        {
            throw new ArgumentException("Eine Seite kann nicht sich selbst oder einem Unterelement untergeordnet werden.");
        }
        var securityItem = parent ?? map.GetValueOrDefault(CmsContentMigrations.DefaultPageId);
        if (securityItem is null || !await CanEditAsync(user, securityItem))
        {
            throw new UnauthorizedAccessException("Zum Verschieben fehlt die Berechtigung für den neuen Ordner.");
        }

        var descendantIds = GetDescendantIds(items, item.ContentItemId).ToList();
        var changed = new List<ContentItem> { item };
        changed.AddRange(descendantIds.Select(id => map[id]));
        if (publish)
        {
            foreach (var changedItem in changed)
            {
                if (!await CanPublishAsync(user, changedItem))
                {
                    throw new UnauthorizedAccessException("Zum Veröffentlichen fehlt die Berechtigung.");
                }
            }
        }

        item.DisplayText = title;
        item.Alter<TitlePart>(part => part.Title = title);
        item.Alter<HomeCloudPagePart>(part =>
        {
            part.ParentContentItemId = parent?.ContentItemId;
            part.Position = position;
            part.IsFolder = isFolder;
        });
        map[item.ContentItemId] = item;
        var changedIds = changed.Select(changedItem => changedItem.ContentItemId).ToHashSet(StringComparer.Ordinal);
        foreach (var changedItem in changed)
        {
            var part = GetPart(changedItem);
            var changedParent = string.IsNullOrWhiteSpace(part.ParentContentItemId)
                ? null
                : map.GetValueOrDefault(part.ParentContentItemId);
            var cachedPath = GetCreateTreePath(changedItem, changedParent, map);
            var level = changedParent is null
                ? 0
                : GetDepth(changedParent, map, new HashSet<string>(StringComparer.Ordinal)) + 1;
            changedItem.Alter<HomeCloudPagePart>(hierarchy =>
            {
                hierarchy.CachedPath = cachedPath;
                hierarchy.Level = level;
            });
            var lastSegment = changedItem.ContentItemId == item.ContentItemId
                ? Slugify(title)
                : GetLastSegment(GetAutoroutePath(changedItem)) ?? Slugify(GetTitle(changedItem));
            changedItem.Alter<AutoroutePart>(route =>
                route.Path = CombinePath(GetAutorouteParentPath(changedParent), lastSegment));
        }
        EnsureUniquePaths(changed, items, changedIds);

        foreach (var changedItem in changed)
        {
            await contentManager.UpdateAsync(changedItem);
            if (publish && !await contentManager.PublishAsync(changedItem))
            {
                throw new InvalidOperationException("Eine Seite konnte nicht veröffentlicht werden.");
            }
        }
        if (parent is not null)
        {
            parent.Alter<HomeCloudPagePart>(part => part.IsFolder = true);
            await contentManager.UpdateAsync(parent);
            if (publish && await CanPublishAsync(user, parent))
            {
                await contentManager.PublishAsync(parent);
            }
        }
    }

    public async Task MoveAsync(
        string contentItemId, string? parentContentItemId, int position, string? baseVersion,
        ClaimsPrincipal user, string? targetContentItemId = null, string? placement = null,
        CancellationToken cancellationToken = default)
    {
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var item = items.FirstOrDefault(candidate => candidate.ContentItemId == contentItemId)
            ?? throw new ArgumentException("Die Seite wurde nicht gefunden.");
        var part = GetPart(item);
        var normalizedPlacement = string.IsNullOrWhiteSpace(placement)
            ? null
            : placement.Trim().ToLowerInvariant();

        // Ohne neue Platzierungsinformation bleibt das ursprüngliche
        // Verschieben auf eine numerische Position unverändert.
        if (normalizedPlacement is null)
        {
            await UpdateAsync(item.ContentItemId, GetTitle(item), parentContentItemId, position,
                part.IsFolder, item.Published, baseVersion, user, cancellationToken);
            return;
        }

        if (normalizedPlacement is not ("before" or "after" or "into" or "append"))
        {
            throw new ArgumentException("Die Platzierungsart ist ungültig.");
        }

        string? destinationParentId = string.IsNullOrWhiteSpace(parentContentItemId)
            ? null
            : parentContentItemId;
        string? targetId = null;
        var insertAtEnd = normalizedPlacement is "into" or "append";
        if (normalizedPlacement is "before" or "after" or "into")
        {
            var target = items.FirstOrDefault(candidate => candidate.ContentItemId == targetContentItemId)
                ?? throw new ArgumentException("Das Platzierungselement wurde nicht gefunden.");
            if (target.ContentItemId == item.ContentItemId)
            {
                throw new ArgumentException("Eine Seite kann nicht relativ zu sich selbst platziert werden.");
            }
            if (normalizedPlacement == "into")
            {
                destinationParentId = target.ContentItemId;
            }
            else
            {
                destinationParentId = GetParentId(target);
                targetId = target.ContentItemId;
            }
        }

        // Die Geschwisterliste wird ohne das verschobene Element sortiert.
        // Danach wird es an der gewünschten Stelle eingefügt und die Liste
        // durchgehend nummeriert. So funktionieren auch gleiche Alt-Positionen.
        var siblings = items
            .Where(candidate => GetParentId(candidate) == destinationParentId &&
                candidate.ContentItemId != item.ContentItemId)
            .OrderBy(candidate => GetPart(candidate).Position)
            .ThenBy(GetTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var insertIndex = insertAtEnd ? siblings.Count : 0;
        if (targetId is not null)
        {
            insertIndex = siblings.FindIndex(candidate => candidate.ContentItemId == targetId);
            if (insertIndex < 0)
            {
                throw new ArgumentException("Das Platzierungselement ist nicht in der Zielebene.");
            }
            if (normalizedPlacement == "after")
            {
                insertIndex++;
            }
        }
        siblings.Insert(insertIndex, item);

        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < siblings.Count; index++)
        {
            positions[siblings[index].ContentItemId] = index;
        }

        await ValidateSiblingPositionsAsync(siblings, positions, item.ContentItemId, user);

        await UpdateAsync(item.ContentItemId, GetTitle(item), destinationParentId,
            positions[item.ContentItemId], part.IsFolder, item.Published, baseVersion, user, cancellationToken);

        await UpdateSiblingPositionsAsync(siblings, positions, item.ContentItemId, cancellationToken);
    }

    /// <summary>
    /// Sortiert nach einer Platzierungsänderung im Orchard-Editor die Geschwisterliste.
    /// Die aktuelle Seite wurde dabei bereits mit Parent und Position gespeichert.
    /// </summary>
    public async Task ReorderAfterUpdateAsync(
        ContentItem item, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        using var serviceUpdate = BeginServiceUpdate();
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var current = items.FirstOrDefault(candidate => candidate.ContentItemId == item.ContentItemId)
            ?? throw new ArgumentException("Die Seite wurde nicht gefunden.");
        var part = GetPart(current);
        var siblings = items
            .Where(candidate => GetParentId(candidate) == GetParentId(current) &&
                candidate.ContentItemId != current.ContentItemId)
            .OrderBy(candidate => GetPart(candidate).Position)
            .ThenBy(GetTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var insertIndex = Math.Clamp(part.Position, 0, siblings.Count);
        siblings.Insert(insertIndex, current);

        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < siblings.Count; index++)
        {
            positions[siblings[index].ContentItemId] = index;
        }

        await ValidateSiblingPositionsAsync(siblings, positions, current.ContentItemId, user);
        await UpdateSiblingPositionsAsync(siblings, positions, current.ContentItemId, cancellationToken);
    }

    public async Task DeleteAsync(
        string contentItemId, string? baseVersion,
        ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        if (string.Equals(contentItemId, CmsContentMigrations.DefaultPageId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Die Startseite kann nicht gelöscht werden.");
        }
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(item => item.ContentItemId, StringComparer.Ordinal);
        var item = map.GetValueOrDefault(contentItemId)
            ?? throw new ArgumentException("Die Seite wurde nicht gefunden.");
        EnsureVersion(item, baseVersion);
        var ids = new List<string> { item.ContentItemId };
        ids.AddRange(GetDescendantIds(items, item.ContentItemId));
        foreach (var id in ids)
        {
            if (!await CanDeleteAsync(user, map[id]))
            {
                throw new UnauthorizedAccessException("Zum Löschen fehlt die Berechtigung.");
            }
        }
        ids.Reverse();
        foreach (var id in ids)
        {
            if (!await contentManager.RemoveAsync(map[id]))
            {
                throw new InvalidOperationException("Eine Seite konnte nicht gelöscht werden.");
            }
        }
    }

    public async Task PrepareAdminItemAsync(
        ContentItem item, HomeCloudPagePart part, CancellationToken cancellationToken = default)
    {
        if (IsServiceUpdate)
        {
            return;
        }
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(candidate => candidate.ContentItemId, StringComparer.Ordinal);
        map[item.ContentItemId] = item;
        var parentId = string.IsNullOrWhiteSpace(part.ParentContentItemId) ? null : part.ParentContentItemId;
        var parent = parentId is null ? null : map.GetValueOrDefault(parentId);
        if (parentId == item.ContentItemId || IsDescendant(items, item.ContentItemId, parentId))
        {
            throw new ArgumentException("Eine Seite kann nicht sich selbst oder einem Unterelement untergeordnet werden.");
        }
        if (parent is not null && !await CanEditAsync(httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(), parent))
        {
            throw new UnauthorizedAccessException("Zum Platzieren in diesem Ordner fehlt die Bearbeitungsberechtigung.");
        }
        var cachedPath = GetCreateTreePath(item, parent, map);
        var level = parent is null
            ? 0
            : GetDepth(parent, map, new HashSet<string>(StringComparer.Ordinal)) + 1;
        item.Alter<HomeCloudPagePart>(hierarchy =>
        {
            hierarchy.CachedPath = cachedPath;
            hierarchy.Level = level;
        });
        item.Alter<AutoroutePart>(route =>
            route.Path = GetUniqueAutoroutePath(GetTitle(item), parent, items,
                new HashSet<string>(StringComparer.Ordinal) { item.ContentItemId }));
    }

    public async Task RepathDescendantsAsync(
        ContentItem item, CancellationToken cancellationToken = default)
    {
        if (IsServiceUpdate)
        {
            return;
        }
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var map = items.ToDictionary(candidate => candidate.ContentItemId, StringComparer.Ordinal);
        map[item.ContentItemId] = item;
        var descendantIds = GetDescendantIds(items, item.ContentItemId).ToList();
        if (descendantIds.Count == 0)
        {
            return;
        }
        var descendants = descendantIds.Select(id => map[id]).ToList();
        var changedIds = descendants.Select(candidate => candidate.ContentItemId)
            .ToHashSet(StringComparer.Ordinal);
        using var serviceUpdate = BeginServiceUpdate();
        foreach (var descendant in descendants)
        {
            var part = GetPart(descendant);
            var parentId = GetParentId(descendant);
            var parent = parentId is null ? null : map.GetValueOrDefault(parentId);
            var cachedPath = GetCreateTreePath(descendant, parent, map);
            var level = parent is null
                ? 0
                : GetDepth(parent, map, new HashSet<string>(StringComparer.Ordinal)) + 1;
            descendant.Alter<HomeCloudPagePart>(hierarchy =>
            {
                hierarchy.CachedPath = cachedPath;
                hierarchy.Level = level;
            });
            var lastSegment = GetLastSegment(GetAutoroutePath(descendant)) ?? Slugify(GetTitle(descendant));
            descendant.Alter<AutoroutePart>(route =>
                route.Path = CombinePath(GetAutorouteParentPath(parent), lastSegment));
        }
        EnsureUniquePaths(descendants, items, changedIds);
        foreach (var descendant in descendants)
        {
            await contentManager.UpdateAsync(descendant);
            if (descendant.Published && await CanPublishAsync(httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(), descendant))
            {
                await contentManager.PublishAsync(descendant);
            }
        }
    }

    public async Task<bool> HasChildrenAsync(ContentItem item, CancellationToken cancellationToken = default)
    {
        var items = await GetPagesAsync(publishedOnly: false, cancellationToken);
        return items.Any(candidate => GetParentId(candidate) == item.ContentItemId);
    }

    private async Task ValidateSiblingPositionsAsync(
        IReadOnlyList<ContentItem> siblings,
        IReadOnlyDictionary<string, int> positions,
        string sourceId,
        ClaimsPrincipal user)
    {
        foreach (var sibling in siblings)
        {
            if (sibling.ContentItemId == sourceId ||
                GetPart(sibling).Position == positions[sibling.ContentItemId])
            {
                continue;
            }
            if (!await CanEditAsync(user, sibling))
            {
                throw new UnauthorizedAccessException("Zum Umsortieren fehlt die Bearbeitungsberechtigung.");
            }
            if (sibling.Published && !await CanPublishAsync(user, sibling))
            {
                throw new UnauthorizedAccessException("Zum Umsortieren fehlt die Veröffentlichungsberechtigung.");
            }
        }
    }

    private async Task UpdateSiblingPositionsAsync(
        IReadOnlyList<ContentItem> siblings,
        IReadOnlyDictionary<string, int> positions,
        string sourceId,
        CancellationToken cancellationToken)
    {
        // Das Source-Update kann den ContentManager-Cache erneuern. Deshalb
        // die Geschwister erneut laden, statt veraltete Versions-Objekte zu
        // speichern.
        var updatedItems = await GetPagesAsync(publishedOnly: false, cancellationToken);
        var updatedMap = updatedItems.ToDictionary(candidate => candidate.ContentItemId, StringComparer.Ordinal);
        foreach (var sibling in siblings)
        {
            if (sibling.ContentItemId == sourceId)
            {
                continue;
            }
            var newPosition = positions[sibling.ContentItemId];
            var latestSibling = updatedMap.GetValueOrDefault(sibling.ContentItemId)
                ?? throw new InvalidOperationException("Eine Seite wurde während der Umsortierung nicht gefunden.");
            var siblingPart = GetPart(latestSibling);
            if (siblingPart.Position == newPosition)
            {
                continue;
            }
            latestSibling.Alter<HomeCloudPagePart>(part => part.Position = newPosition);
            await contentManager.UpdateAsync(latestSibling);
            if (latestSibling.Published && !await contentManager.PublishAsync(latestSibling))
            {
                throw new InvalidOperationException("Eine Seite konnte nicht veröffentlicht werden.");
            }
        }
    }

    private async Task<IReadOnlyList<ContentItem>> GetPagesAsync(
        bool publishedOnly, CancellationToken cancellationToken)
    {
        var indices = publishedOnly
            ? await session.Query<ContentItem, ContentItemIndex>(query =>
                query.ContentType == "Page" && query.Published == true).ListAsync(cancellationToken)
            : await session.Query<ContentItem, ContentItemIndex>(query =>
                query.ContentType == "Page" && query.Latest == true).ListAsync(cancellationToken);
        var items = await contentManager.LoadAsync(indices);
        return items.Where(item => item is not null).ToArray();
    }

    private async Task<PageNavigationItem?> BuildAdminNodeAsync(
        ContentItem item, IReadOnlyDictionary<string, ContentItem> map, ClaimsPrincipal user,
        string? excludedContentItemId, ISet<string> visiting, CancellationToken cancellationToken)
    {
        if (item.ContentItemId == excludedContentItemId ||
            !await CanEditAsync(user, item) || !visiting.Add(item.ContentItemId))
        {
            return null;
        }
        var part = GetPart(item);
        var children = new List<PageNavigationItem>();
        foreach (var child in map.Values
                     .Where(candidate => GetParentId(candidate) == item.ContentItemId)
                     .OrderBy(candidate => GetPart(candidate).Position)
                     .ThenBy(GetTitle, StringComparer.OrdinalIgnoreCase))
        {
            var node = await BuildAdminNodeAsync(child, map, user, excludedContentItemId, visiting,
                cancellationToken);
            if (node is not null)
            {
                children.Add(node);
            }
        }
        visiting.Remove(item.ContentItemId);
        return new PageNavigationItem(
            item.ContentItemId,
            GetTitle(item),
            $"/Admin/Contents/ContentItems/{item.ContentItemId}/Edit",
            GetParentId(item),
            part.Position,
            GetDepth(item, map, new HashSet<string>(StringComparer.Ordinal)),
            part.IsFolder || children.Count > 0,
            children,
            GetVersion(item));
    }

    private async Task<PageNavigationItem?> BuildNavigationNodeAsync(
        ContentItem item, IReadOnlyDictionary<string, ContentItem> map, ClaimsPrincipal user,
        ISet<string> visiting, CancellationToken cancellationToken)
    {
        if (!await CanViewAsync(user, item) || !visiting.Add(item.ContentItemId))
        {
            return null;
        }
        var part = GetPart(item);
        var children = new List<PageNavigationItem>();
        foreach (var child in map.Values
                     .Where(candidate => GetParentId(candidate) == item.ContentItemId)
                     .OrderBy(candidate => GetPart(candidate).Position)
                     .ThenBy(GetTitle, StringComparer.OrdinalIgnoreCase))
        {
            var node = await BuildNavigationNodeAsync(child, map, user, visiting, cancellationToken);
            if (node is not null)
            {
                children.Add(node);
            }
        }
        visiting.Remove(item.ContentItemId);
        return new PageNavigationItem(
            item.ContentItemId,
            GetTitle(item),
            item.ContentItemId == CmsContentMigrations.DefaultPageId
                ? "/home"
                : await ResolveUrlAsync(item),
            GetParentId(item),
            part.Position,
            part.Level,
            part.IsFolder || children.Count > 0,
            children);
    }

    private async Task<bool> CanViewAsync(ClaimsPrincipal user, ContentItem item) =>
        await authorizationService.AuthorizeAsync(user, CommonPermissions.ViewContent, item);

    private async Task<bool> CanEditAsync(ClaimsPrincipal user, ContentItem item) =>
        await authorizationService.AuthorizeAsync(user, CommonPermissions.EditContent, item);

    private async Task<bool> CanPublishAsync(ClaimsPrincipal user, ContentItem item) =>
        await authorizationService.AuthorizeAsync(user, CommonPermissions.PublishContent, item);

    private async Task<bool> CanDeleteAsync(ClaimsPrincipal user, ContentItem item) =>
        await authorizationService.AuthorizeAsync(user, CommonPermissions.DeleteContent, item);

    private async Task<string?> ResolveUrlAsync(ContentItem item)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return null;
        }
        var metadata = await contentManager.PopulateAspectAsync<ContentItemMetadata>(item);
        if (metadata.DisplayRouteValues is null)
        {
            return null;
        }
        var url = linkGenerator.GetPathByRouteValues(httpContext, string.Empty, metadata.DisplayRouteValues);
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    private static HomeCloudPagePart GetPart(ContentItem item) =>
        item.TryGet<HomeCloudPagePart>(out var part) ? part : new HomeCloudPagePart();

    private static string? GetParentId(ContentItem item)
    {
        var parentId = GetPart(item).ParentContentItemId;
        return string.IsNullOrWhiteSpace(parentId) ? null : parentId;
    }

    private static string GetTitle(ContentItem item) =>
        item.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title)
            ? titlePart.Title
            : item.DisplayText ?? item.ContentItemId;

    private static string? GetAutoroutePath(ContentItem item) =>
        item.TryGet<AutoroutePart>(out var route) && !string.IsNullOrWhiteSpace(route.Path)
            ? route.Path.Trim('/')
            : null;

    private static string? GetAutorouteParentPath(ContentItem? parent) =>
        parent is null || parent.ContentItemId == CmsContentMigrations.DefaultPageId
            ? ""
            : GetAutoroutePath(parent) ?? "";

    private static string GetCreateTreePath(
        ContentItem item, ContentItem? parent, IReadOnlyDictionary<string, ContentItem> map)
    {
        if (parent is null)
        {
            return item.ContentItemId;
        }
        return $"{GetCachedPath(parent, map, new HashSet<string>(StringComparer.Ordinal))}/{item.ContentItemId}";
    }

    private static string GetCachedPath(
        ContentItem item, IReadOnlyDictionary<string, ContentItem> map, ISet<string> visiting)
    {
        var part = GetPart(item);
        if (!string.IsNullOrWhiteSpace(part.CachedPath))
        {
            return part.CachedPath;
        }
        if (!visiting.Add(item.ContentItemId))
        {
            throw new InvalidOperationException("Die Seitenhierarchie enthält einen Zyklus.");
        }
        var parentId = GetParentId(item);
        var path = parentId is not null && map.TryGetValue(parentId, out var parent)
            ? $"{GetCachedPath(parent, map, visiting)}/{item.ContentItemId}"
            : item.ContentItemId;
        visiting.Remove(item.ContentItemId);
        return path;
    }

    private static int GetDepth(
        ContentItem item, IReadOnlyDictionary<string, ContentItem> map, ISet<string> visiting)
    {
        if (!visiting.Add(item.ContentItemId))
        {
            return 0;
        }
        var parentId = GetParentId(item);
        var depth = parentId is not null && map.TryGetValue(parentId, out var parent)
            ? GetDepth(parent, map, visiting) + 1
            : 0;
        visiting.Remove(item.ContentItemId);
        return depth;
    }

    private static IEnumerable<string> GetDescendantIds(
        IReadOnlyCollection<ContentItem> items, string contentItemId)
    {
        var result = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { contentItemId };
        var queue = new Queue<string>();
        queue.Enqueue(contentItemId);
        while (queue.Count > 0)
        {
            var parentId = queue.Dequeue();
            foreach (var child in items.Where(item => GetParentId(item) == parentId))
            {
                if (!visited.Add(child.ContentItemId))
                {
                    throw new InvalidOperationException("Die Seitenhierarchie enthält einen Zyklus.");
                }
                result.Add(child.ContentItemId);
                queue.Enqueue(child.ContentItemId);
            }
        }
        return result;
    }

    private static bool IsDescendant(
        IReadOnlyCollection<ContentItem> items, string contentItemId, string? possibleAncestorId)
    {
        if (possibleAncestorId is null)
        {
            return false;
        }
        return GetDescendantIds(items, contentItemId).Contains(possibleAncestorId, StringComparer.Ordinal);
    }

    private static int NextPosition(IReadOnlyCollection<ContentItem> items, string? parentId)
    {
        var normalizedParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId;
        return items
            .Where(item => GetParentId(item) == normalizedParentId)
            .Select(item => GetPart(item).Position)
            .DefaultIfEmpty(-1)
            .Max() + 1;
    }

    private static string GetUniqueAutoroutePath(
        string title, ContentItem? parent, IReadOnlyCollection<ContentItem> items,
        ISet<string>? exclude)
    {
        var basePath = CombinePath(GetAutorouteParentPath(parent), Slugify(title));
        var used = items
            .Where(item => exclude is null || !exclude.Contains(item.ContentItemId))
            .Select(GetAutoroutePath)
            .Where(path => path is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = basePath;
        var suffix = 2;
        while (used.Contains(candidate))
        {
            candidate = $"{basePath}-{suffix++}";
        }
        return candidate;
    }

    private static void EnsureUniquePaths(
        IReadOnlyCollection<ContentItem> changed, IReadOnlyCollection<ContentItem> all,
        ISet<string> changedIds)
    {
        var used = all
            .Where(item => !changedIds.Contains(item.ContentItemId))
            .Select(GetAutoroutePath)
            .Where(path => path is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in changed)
        {
            var basePath = GetAutoroutePath(item) ?? Slugify(GetTitle(item));
            var candidate = basePath;
            var suffix = 2;
            while (used.Contains(candidate))
            {
                candidate = $"{basePath}-{suffix++}";
            }
            item.Alter<AutoroutePart>(route => route.Path = candidate);
            used.Add(candidate);
        }
    }

    private static string CombinePath(string? parentPath, string? lastSegment)
    {
        var parent = parentPath?.Trim('/') ?? "";
        var child = lastSegment?.Trim('/') ?? "";
        return string.IsNullOrEmpty(parent) ? child : $"{parent}/{child}";
    }

    private static string? GetLastSegment(string? path) =>
        string.IsNullOrWhiteSpace(path)
            ? null
            : path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();

    private static string GetVersion(ContentItem item) =>
        $"{item.ContentItemVersionId}:{item.ModifiedUtc?.Ticks ?? 0}";

    private static void EnsureVersion(ContentItem item, string? baseVersion)
    {
        if (!string.IsNullOrWhiteSpace(baseVersion) &&
            !string.Equals(baseVersion, GetVersion(item), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Die Seite wurde zwischenzeitlich geändert. Bitte laden Sie die Seite neu.");
        }
    }

    private sealed class ServiceUpdateScope(Action restore) : IDisposable
    {
        private Action? _restore = restore;

        public void Dispose()
        {
            _restore?.Invoke();
            _restore = null;
        }
    }

    private static string Slugify(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder();
        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }
        var slug = Regex.Replace(builder.ToString().ToLowerInvariant().Replace("ß", "ss"), "[^a-z0-9]+", "-")
            .Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "seite" : slug;
    }
}
