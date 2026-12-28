using OrchardCore.ContentManagement;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Dauerhafter, nicht geheimer Sync-Outbox für retrybare KB-Vorgänge.</summary>
public sealed class KnowledgeBaseSyncOutboxService(
    HomeCloudStore store,
    IContentManager contentManager,
    KnowledgeBaseSyncService knowledgeBaseSync)
{
    public async Task<KnowledgeBaseSyncOutbox> EnqueueAsync(
        ContentItem folder, HomeCloudNoteFolderPart settings, bool remove,
        HomeCloudUserContext user, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = folder.TryGet<HomeCloudNoteFolderPart>(out var folderPart) &&
            !string.IsNullOrWhiteSpace(folderPart.OwnerUserId)
            ? folderPart.OwnerUserId
            : folder.Owner;
        var entry = new KnowledgeBaseSyncOutbox
        {
            FolderContentItemId = folder.ContentItemId,
            OwnerUserId = string.IsNullOrWhiteSpace(owner) ? user.Id : owner,
            Operation = remove ? "remove" : "sync",
            KnowledgeBaseUrl = settings.KnowledgeBaseUrl,
            KnowledgeBaseTokenEnv = settings.KnowledgeBaseTokenEnv,
            KnowledgeBaseName = settings.KnowledgeBaseName,
            Status = "pending",
            CreatedAt = now,
            UpdatedAt = now,
        };
        await store.SaveAsync(entry, entry.OwnerUserId, entry.OwnerUserId, HomeCloudKinds.KnowledgeBaseSyncOutbox,
            cancellationToken: cancellationToken);
        return entry;
    }

    public async Task MarkSucceededAsync(KnowledgeBaseSyncOutbox entry, CancellationToken cancellationToken = default)
    {
        entry.Status = "succeeded";
        entry.Error = "";
        entry.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync(entry, cancellationToken);
    }

    public async Task MarkFailedAsync(
        KnowledgeBaseSyncOutbox entry, Exception exception, CancellationToken cancellationToken = default)
    {
        entry.Status = "failed";
        // Keine URLs, Tokens, Notizinhalte oder rohen Exception-Meldungen persistieren.
        entry.Error = $"KB-Sync-Fehler: {exception.GetType().Name}";
        entry.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync(entry, cancellationToken);
    }

    public async Task RetryPendingRemovalsAsync(
        HomeCloudUserContext user, CancellationToken cancellationToken = default)
    {
        var entries = await store.ListAsync<KnowledgeBaseSyncOutbox>(user.Id,
            HomeCloudKinds.KnowledgeBaseSyncOutbox, cancellationToken);
        var retryBefore = DateTimeOffset.UtcNow.AddMinutes(-1);
        foreach (var entry in entries.Where(entry =>
                     entry.Operation == "remove" &&
                     (entry.Status is "pending" or "failed") &&
                     entry.UpdatedAt <= retryBefore))
        {
            try
            {
                var folder = await contentManager.GetAsync(entry.FolderContentItemId, VersionOptions.Published)
                    ?? await contentManager.GetAsync(entry.FolderContentItemId, VersionOptions.Latest);
                if (folder is null)
                {
                    // Nach dem Löschen ist kein ContentItem mehr ladbar. Der Placeholder
                    // enthält nur Owner und Connection für die autorisierte Bereinigung.
                    folder = new ContentItem
                    {
                        ContentItemId = entry.FolderContentItemId,
                        ContentType = NoteContentTypes.NoteFolder,
                        Owner = entry.OwnerUserId,
                        Published = true,
                    };
                    folder.Weld(new HomeCloudNoteFolderPart { OwnerUserId = entry.OwnerUserId });
                }
                var settings = new HomeCloudNoteFolderPart
                {
                    OwnerUserId = entry.OwnerUserId,
                    KnowledgeBaseUrl = entry.KnowledgeBaseUrl,
                    KnowledgeBaseTokenEnv = entry.KnowledgeBaseTokenEnv,
                    KnowledgeBaseName = entry.KnowledgeBaseName,
                    KnowledgeBaseSync = false,
                };
                await knowledgeBaseSync.RemoveAsync(folder, settings, cancellationToken);
                entry.Status = "succeeded";
                entry.Error = "";
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                entry.Status = "failed";
                entry.Error = $"KB-Sync-Fehler: {exception.GetType().Name}";
            }
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveRetryStatusAsync(entry);
        }
    }

    public async Task<int> CountPendingRemovalsAsync(
        string userId, CancellationToken cancellationToken = default)
    {
        var entries = await store.ListAsync<KnowledgeBaseSyncOutbox>(userId,
            HomeCloudKinds.KnowledgeBaseSyncOutbox, cancellationToken);
        return entries.Count(entry => entry.Operation == "remove" &&
            (entry.Status is "pending" or "failed"));
    }

    public async Task<KnowledgeBaseSyncOutbox?> GetLatestAsync(
        string folderContentItemId, string userId, CancellationToken cancellationToken = default)
    {
        var entries = await store.ListAsync<KnowledgeBaseSyncOutbox>(userId,
            HomeCloudKinds.KnowledgeBaseSyncOutbox, cancellationToken);
        return entries
            .Where(entry => string.Equals(entry.FolderContentItemId, folderContentItemId, StringComparison.Ordinal))
            .OrderByDescending(entry => entry.UpdatedAt)
            .FirstOrDefault();
    }

    private async Task SaveRetryStatusAsync(KnowledgeBaseSyncOutbox entry)
    {
        try
        {
            await SaveAsync(entry, CancellationToken.None);
        }
        catch (YesSql.ConcurrencyException)
        {
            // Der Retry-Endpunkt ändert keine ContentItems. Nach einem Konflikt
            // daher Session zurücksetzen und den neuesten Outbox-Stand laden.
            await store.ResetAsync();
            var fresh = await store.GetAsync<KnowledgeBaseSyncOutbox>(entry.Id, entry.UserId,
                HomeCloudKinds.KnowledgeBaseSyncOutbox, CancellationToken.None);
            if (fresh is null)
            {
                return;
            }
            fresh.Status = entry.Status;
            fresh.Error = entry.Error;
            fresh.UpdatedAt = entry.UpdatedAt;
            await store.SaveAsync(fresh, fresh.UserId, fresh.UserName,
                HomeCloudKinds.KnowledgeBaseSyncOutbox, cancellationToken: CancellationToken.None,
                checkConcurrency: false);
        }
    }

    private Task SaveAsync(KnowledgeBaseSyncOutbox entry, CancellationToken cancellationToken) =>
        store.SaveAsync(entry, entry.UserId, entry.UserName, HomeCloudKinds.KnowledgeBaseSyncOutbox,
            cancellationToken: cancellationToken, checkConcurrency: false);
}
