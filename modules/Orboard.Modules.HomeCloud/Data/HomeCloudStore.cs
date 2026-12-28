using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Orboard.Modules.HomeCloud.Models;
using YesSql;

namespace Orboard.Modules.HomeCloud.Data;

public enum HomeCloudLayoutSaveResult
{
    Saved,
    NotFound,
    Conflict,
}

/// <summary>Zugriff auf die HomeCloud-Dokumente über die OrchardCore-YesSql-Session.</summary>
public sealed class HomeCloudStore(ISession session)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PostitLocks = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public async Task<IReadOnlyList<T>> ListAsync<T>(string userId, string kind, CancellationToken cancellationToken = default)
        where T : HomeCloudEntity
    {
        var records = await session.Query<HomeCloudRecord, HomeCloudRecordIndex>(
            index => index.UserId == userId && index.Kind == kind).ListAsync(cancellationToken);

        return records.Select(record =>
        {
            var entity = Deserialize<T>(record.Payload);
            entity.Id = record.Id;
            entity.UserId = record.UserId;
            return entity;
        }).ToList();
    }

    public async Task<IReadOnlyList<Note>> ListNotesAsync(
        string userId, string? folder, CancellationToken cancellationToken = default)
    {
        var notes = await ListAsync<Note>(userId, HomeCloudKinds.Note, cancellationToken);
        return notes.Where(note => NoteWidgetSettings.FolderEquals(note.Folder, folder)).ToList();
    }

    public async Task<T?> GetAsync<T>(long id, string userId, string kind, CancellationToken cancellationToken = default)
        where T : HomeCloudEntity
    {
        var record = (await session.GetAsync<HomeCloudRecord>(new[] { id }, collection: null, cancellationToken)).FirstOrDefault();
        if (record is null || record.UserId != userId || record.Kind != kind)
        {
            return null;
        }

        var entity = Deserialize<T>(record.Payload);
        entity.Id = record.Id;
        entity.UserId = record.UserId;
        return entity;
    }

    public async Task<T?> FindByKeyAsync<T>(string kind, string key, CancellationToken cancellationToken = default)
        where T : HomeCloudEntity
    {
        var record = await session.Query<HomeCloudRecord, HomeCloudRecordIndex>(
            index => index.Kind == kind && index.Key == key).FirstOrDefaultAsync(cancellationToken);
        if (record is null)
        {
            return null;
        }

        var entity = Deserialize<T>(record.Payload);
        entity.Id = record.Id;
        entity.UserId = record.UserId;
        return entity;
    }

    public async Task<T> SaveAsync<T>(T entity, string userId, string userName, string kind, string? key = null,
        CancellationToken cancellationToken = default, bool checkConcurrency = true)
        where T : HomeCloudEntity
    {
        var record = entity.Id == 0
            ? null
            : (await session.GetAsync<HomeCloudRecord>(new[] { entity.Id }, collection: null, cancellationToken)).FirstOrDefault();

        if (record is not null && (record.UserId != userId || record.Kind != kind))
        {
            throw new InvalidOperationException("Der HomeCloud-Eintrag gehört nicht zu diesem Benutzer.");
        }

        record ??= new HomeCloudRecord { UserId = userId, Kind = kind };
        entity.Id = record.Id;
        entity.UserId = userId;
        entity.UserName = userName;
        record.UserId = userId;
        record.Kind = kind;

        if (entity is Note note && kind == HomeCloudKinds.Note)
        {
            if (string.IsNullOrWhiteSpace(note.Folder))
            {
                note.Folder = NoteWidgetSettings.DefaultFolder;
            }
            // Browser-Notizen sind gewöhnliche Notizen. Ein alter Postit-Schlüssel
            // wird beim Speichern entfernt, statt eine benutzerweite Singleton-Regel zu erzwingen.
            if (key is null && string.Equals(record.Key, HomeCloudKinds.PostitKey, StringComparison.Ordinal))
            {
                key = "";
            }
        }
        record.Key = key ?? record.Key ?? "";
        if (entity is CalendarEvent calendarEvent)
        {
            record.Name = calendarEvent.Name ?? "";
            record.Uid = calendarEvent.Uid ?? "";
        }
        else
        {
            record.Name = "";
            record.Uid = "";
        }

        // YesSql vergibt die Dokument-ID innerhalb von SaveAsync. Erst danach
        // den fachlichen Payload mit der finalen ID serialisieren.
        // OrchardCore committed den Tenant-Scope am Request-Ende. Nicht nach
        // jedem Einzelwrite committen: mehrere Änderungen bleiben so atomar und
        // die Identity Map bleibt für weitere Reads in diesem Request gültig.
        await session.SaveAsync(record, checkConcurrency: checkConcurrency, cancellationToken: cancellationToken);
        entity.Id = record.Id;
        entity.UserId = userId;
        entity.UserName = userName;
        record.Payload = JsonSerializer.Serialize(entity, JsonOptions);
        return entity;
    }

    /// <summary>
    /// Legt eine Notiz an. Bei "once" wird das Postit pro Benutzer nur einmal
    /// erzeugt. Die Sperre umfasst auch den Commit, damit eine zweite Anfrage
    /// nicht bereits den noch nicht sichtbaren ersten Stand prüfen kann.
    /// </summary>
    public async Task<Note?> CreateNoteAsync(Note note, string userId, string userName, bool once,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(note);
        if (string.Equals(note.Title, "Postit", StringComparison.OrdinalIgnoreCase))
        {
            note.Title = "Postit";
            once = true;
        }
        if (!once)
        {
            await SaveAsync(note, userId, userName, HomeCloudKinds.Note, cancellationToken: cancellationToken);
            return note;
        }

        note.Title = "Postit";
        var postitLock = PostitLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await postitLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await ListAsync<Note>(userId, HomeCloudKinds.Note, cancellationToken);
            if (existing.Any(item => string.Equals(item.Title, "Postit", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            await SaveAsync(note, userId, userName, HomeCloudKinds.Note, HomeCloudKinds.PostitKey, cancellationToken);
            await CommitAsync(cancellationToken);
            return note;
        }
        catch (Exception exception) when (IsUniqueViolation(exception))
        {
            // Der Unique-Index hat den konkurrierenden Request stoppt. Die
            // Session muss ihren fehlgeschlagenen Transaktionsstand verwerfen,
            // damit der Controller anschließend sauber 409 liefern kann.
            await session.ResetAsync();
            return null;
        }
        finally
        {
            postitLock.Release();
        }
    }

    public static bool IsUniqueViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is not DbException databaseException) continue;
            if (databaseException.ErrorCode is 19 or 1062 or 2601 or 2627 ||
                string.Equals(databaseException.SqlState, "23505", StringComparison.Ordinal))
            {
                return true;
            }
            if (databaseException.Message.Contains("unique", StringComparison.OrdinalIgnoreCase) ||
                databaseException.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public async Task DeleteAsync(long id, string userId, string kind, CancellationToken cancellationToken = default)
    {
        var record = (await session.GetAsync<HomeCloudRecord>(new[] { id }, collection: null, cancellationToken)).FirstOrDefault();
        if (record is null || record.UserId != userId || record.Kind != kind)
        {
            return;
        }

        // YesSql prüft Versionen bei Delete nicht. Ein kurz vorheriges
        // Update mit checkConcurrency erzwingt daher die optimistic lock;
        // FlushAsync schreibt es ohne Commit, Delete folgt in derselben
        // Tenant-Transaktion.
        await session.SaveAsync(record, checkConcurrency: true, cancellationToken: cancellationToken);
        await session.FlushAsync(cancellationToken);

        // FlushAsync überführt den Datensatz in den Identity Map. Vor dem
        // Delete muss er davon abgetrennt werden; andernfalls versucht YesSql
        // bei der nächsten Auto-Flush noch ein Update des gelöschten Dokuments.
        session.Detach(record, collection: null);
        session.Delete(record);
    }

    /// <summary>
    /// Speichert ein komplettes Dashboard-Layout in einer Transaktion. Zuerst
    /// werden sämtliche Instanzen und ihre Zugehörigkeit geprüft; erst danach
    /// wird etwas verändert. Ein Concurrency-Fehler verwirft die Session.
    /// </summary>
    public async Task<HomeCloudLayoutSaveResult> SaveLayoutAsync(
        string userId,
        string userName,
        IReadOnlyList<LayoutItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var instances = new List<WidgetInstance>(items.Count);
        foreach (var item in items)
        {
            var instance = await GetAsync<WidgetInstance>(item.Id, userId, HomeCloudKinds.Widget, cancellationToken);
            if (instance is null)
            {
                return HomeCloudLayoutSaveResult.NotFound;
            }

            instances.Add(instance);
        }

        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                var instance = instances[index];
                instance.X = item.X;
                instance.Y = item.Y;
                instance.W = item.W;
                instance.H = item.H;
                await SaveAsync(instance, userId, userName, HomeCloudKinds.Widget,
                    cancellationToken: cancellationToken);
            }

            await CommitAsync(cancellationToken);
            return HomeCloudLayoutSaveResult.Saved;
        }
        catch (ConcurrencyException)
        {
            await session.ResetAsync();
            return HomeCloudLayoutSaveResult.Conflict;
        }
        catch
        {
            await session.ResetAsync();
            throw;
        }
    }

    /// <summary>
    /// Commit für DAV-, Kalender- und Layout-Mutationen, deren Antwort vom
    /// erfolgreichen Schreiben abhängt. Andere Browser-Endpunkte nutzen weiterhin
    /// den automatischen Commit des OrchardCore-Shell-Scopes.
    /// </summary>
    public Task CommitAsync(CancellationToken cancellationToken = default) =>
        session.SaveChangesAsync(cancellationToken);

    /// <summary>Verwirft einen fehlgeschlagenen Transaktionsstand vor einer Fehlerantwort.</summary>
    public Task ResetAsync() => session.ResetAsync();

    private static T Deserialize<T>(string payload) where T : HomeCloudEntity =>
        JsonSerializer.Deserialize<T>(payload, JsonOptions)
        ?? throw new InvalidOperationException("Ein HomeCloud-Eintrag konnte nicht gelesen werden.");
}
