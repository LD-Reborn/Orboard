using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Anlage und Auflistung logischer Notiz-Ordner im vorhandenen HomeCloud-Speicher.</summary>
public static class NoteFolderService
{
    public static async Task<IReadOnlyList<NoteFolder>> ListAsync(
        HomeCloudStore store, string userId, CancellationToken cancellationToken = default) =>
        await store.ListAsync<NoteFolder>(userId, HomeCloudKinds.NoteFolder, cancellationToken);

    public static async Task<NoteFolder> EnsureAsync(
        HomeCloudStore store, string userId, string userName, string? name,
        CancellationToken cancellationToken = default)
    {
        var folder = NoteWidgetSettings.NormalizeFolder(name);
        var existing = (await ListAsync(store, userId, cancellationToken))
            .FirstOrDefault(item => string.Equals(item.Name, folder, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var created = new NoteFolder { Name = folder };
        await store.SaveAsync(created, userId, userName, HomeCloudKinds.NoteFolder,
            key: folder.ToLowerInvariant(), cancellationToken: cancellationToken);
        return created;
    }
}
