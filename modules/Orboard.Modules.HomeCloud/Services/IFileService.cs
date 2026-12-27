namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Konfiguration des auf einen Serverordner begrenzten Dateibrowsers.</summary>
public sealed class HomeCloudFileOptions
{
    /// <summary>Absoluter oder relativer Serverordner; ein leerer Wert deaktiviert den Service nicht, sondern wird abgelehnt.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Erlaubt Upload, Ordner anlegen, Umbenennen, Verschieben und Löschen. Standard ist schreibgeschützt.</summary>
    public bool Writable { get; set; }

    /// <summary>Verlangt bei jedem Zugriff einen anderen Mount als das Systemwurzelverzeichnis.</summary>
    public bool RequireMount { get; set; }

    /// <summary>Relative Ordnerpfade, deren Änderungen eine ausdrückliche Bestätigung benötigen.</summary>
    public string[] Protected { get; set; } = [];

    /// <summary>Maximale Dateigröße in Dezimal-GB (1 GB = 1.000.000.000 Bytes); 0 bedeutet unbegrenzt.</summary>
    public long MaxUploadGB { get; set; }
}

/// <summary>Ein Upload wird gegenwärtig von einer anderen Verbindung bearbeitet.</summary>
public sealed class HomeCloudUploadBusyException(string message) : InvalidOperationException(message);

/// <summary>Auf dem Dateisystem ist nicht genug freier Platz.</summary>
public sealed class HomeCloudNoSpaceException(string message) : IOException(message);

/// <summary>Die deklarierte oder gelesene Upload-Größe überschreitet das Limit.</summary>
public sealed class HomeCloudUploadTooLargeException(string message) : Exception(message);

/// <summary>Ein sichtbarer Datei- oder Ordnereintrag; Pfade sind immer relativ zum konfigurierten Root.</summary>
public sealed record HomeCloudFileEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long Size,
    DateTimeOffset LastModifiedUtc);

/// <summary>Speicherplatzdaten des konfigurierten Dateiroots.</summary>
public sealed record HomeCloudFileSpace(long Used, long Total, long Free)
{
    public double Percent => Total == 0 ? 0 : 100d * Used / Total;
}

/// <summary>Ein Eintrag im versteckten Papierkorb; <c>Id</c> ist die zugehörige Trash-ID.</summary>
public sealed record HomeCloudTrashEntry(
    string Id,
    string Name,
    string OriginalPath,
    bool IsDirectory,
    long Size,
    DateTimeOffset DeletedUtc);

/// <summary>Ein geöffneter Download. Der Aufrufer muss das Objekt nach dem Streamen disposed.</summary>
public sealed record HomeCloudFileDownload(Stream Stream, HomeCloudFileEntry Info) : IDisposable
{
    public void Dispose() => Stream.Dispose();
}

/// <summary>Der Zustand einer resumierbaren Upload-Session.</summary>
public sealed record HomeCloudUploadSession(
    string Id,
    long Offset,
    string Directory,
    string Name,
    long Size);

/// <summary>Fortschritt eines Uploads; <see cref="Path"/> ist erst nach dem Abschluss gesetzt.</summary>
public sealed record HomeCloudUploadProgress(long Offset, string? Path);

/// <summary>
/// Asynchrone Dateizugriffe ausschließlich innerhalb des konfigurierten HomeCloud-Root.
/// Alle logischen Pfade verwenden '/' und sind relativ zum Root.
/// </summary>
public interface IFileService
{
    Task<IReadOnlyList<HomeCloudFileEntry>> ListAsync(
        string? directory = "",
        CancellationToken cancellationToken = default);

    Task<HomeCloudFileSpace?> GetSpaceAsync(CancellationToken cancellationToken = default);

    bool IsProtected(string path);

    Task<HomeCloudFileDownload> DownloadAsync(
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Schreibt einen Upload in eine versteckte Temporary-Datei und benennt sie atomar ohne Überschreiben um.
    /// expectedSize ist optional; bei einem seekbaren Stream kann die restliche Länge automatisch verwendet werden.
    /// </summary>
    Task<HomeCloudFileEntry> UploadAsync(
        string directory,
        string name,
        Stream content,
        long? expectedSize = null,
        DateTimeOffset? modifiedUtc = null,
        CancellationToken cancellationToken = default);

    /// <summary>Startet einen Upload mit bekannter Größe; der Rückgabe-Id kann später fortgesetzt werden.</summary>
    Task<HomeCloudUploadSession> StartUploadAsync(
        string directory,
        string name,
        long size,
        DateTimeOffset? modifiedUtc = null,
        CancellationToken cancellationToken = default,
        string? userId = null);

    /// <summary>
    /// Setzt einen Upload an <paramref name="offset"/> fort. Bei unvollständiger Größe bleibt die Session erhalten;
    /// bei vollständiger Größe wird die Temporary-Datei atomar an einem freien Zielnamen abgelegt.
    /// </summary>
    Task<HomeCloudUploadProgress> AppendUploadAsync(
        string uploadId,
        long offset,
        Stream content,
        CancellationToken cancellationToken = default,
        string? userId = null);

    Task CancelUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default,
        string? userId = null);

    Task<HomeCloudFileEntry> CreateDirectoryAsync(
        string directory,
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>Benennt in derselben Ebene um und überschreibt nichts. <paramref name="confirmed"/> erforderlich für geschützte Pfade.</summary>
    Task<HomeCloudFileEntry> RenameAsync(
        string path,
        string newName,
        bool confirmed = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verschiebt einen Datei- oder Ordnereintrag in <paramref name="targetDirectory"/>.
    /// Das Ziel muss bereits existieren; Ordner dürfen nicht in sich selbst und nichts darf überschrieben werden.
    /// <paramref name="confirmed"/> ist für geschützte Quell- und Zielpfade erforderlich.
    /// </summary>
    Task<HomeCloudFileEntry> MoveAsync(
        string path,
        string targetDirectory,
        bool confirmed = false,
        CancellationToken cancellationToken = default);

    /// <summary>Verschiebt Dateien/Ordner in den versteckten Papierkorb .homecloud/trash.</summary>
    Task DeleteAsync(
        string path,
        bool confirmed = false,
        CancellationToken cancellationToken = default);

    /// <summary>Listet vollständig lesbare Einträge im Papierkorb, neueste Löschungen zuerst.</summary>
    Task<IReadOnlyList<HomeCloudTrashEntry>> ListTrashAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stellt einen Trash-Eintrag an seinem ursprünglichen Pfad wieder her und überschreibt nichts.
    /// <paramref name="confirmed"/> ist für geschützte ursprüngliche Pfade erforderlich.
    /// </summary>
    Task<HomeCloudFileEntry> RestoreAsync(
        string id,
        bool confirmed = false,
        CancellationToken cancellationToken = default);

    /// <summary>Löscht einen Trash-Eintrag einschließlich seines Inhalts endgültig.</summary>
    Task DeleteForeverAsync(
        string id,
        bool confirmed = false,
        CancellationToken cancellationToken = default);

    /// <summary>Löscht die übergebenen Trash-IDs nacheinander endgültig.</summary>
    Task<int> EmptyTrashAsync(
        IEnumerable<string> ids,
        bool confirmed = false,
        CancellationToken cancellationToken = default);
}
