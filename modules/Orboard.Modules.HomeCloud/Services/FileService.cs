using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Dateizugriff für einen vom Betriebssystembenutzer les- bzw. schreibbaren Ordner.
/// Es werden keine elevated Rechte benötigt und keine Pfade außerhalb des Roots geöffnet.
/// </summary>
public sealed class FileService : IFileService
{
    private const string InternalDirectory = ".homecloud";
    private const string TrashDirectory = ".homecloud/trash";
    private const string UploadsDirectory = ".homecloud/uploads";
    private const long BytesPerGigabyte = 1_000_000_000L;
    private const long ReservedFreeBytes = 100L * 1024 * 1024;
    private static readonly TimeSpan UploadRetention = TimeSpan.FromDays(7);
    private const int MaximumNameBytes = 240;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions UploadJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _configuredRoot;
    private readonly string _root;
    private readonly StringComparison _pathComparison;
    private readonly bool _writable;
    private readonly bool _requireMount;
    private readonly string[] _protected;
    private readonly long _maxUploadBytes;
    private readonly object _uploadLockSync = new();
    private readonly HashSet<string> _activeUploads = new(StringComparer.Ordinal);

    public FileService(HomeCloudFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Path))
        {
            throw new ArgumentException("HomeCloudFileOptions.Path muss gesetzt sein.", nameof(options));
        }

        if (options.MaxUploadGB < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxUploadGB darf nicht negativ sein.");
        }

        _configuredRoot = Path.GetFullPath(options.Path);
        _root = Path.TrimEndingDirectorySeparator(ResolveConfiguredRoot(_configuredRoot));
        _pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        _writable = options.Writable;
        _requireMount = options.RequireMount;
        _protected = NormalizeProtected(options.Protected);
        _maxUploadBytes = ToUploadBytes(options.MaxUploadGB);
    }

    public bool Writable => _writable;

    public bool IsProtected(string path) => AffectsProtected(path);

    public async Task<HomeCloudFileSpace?> GetSpaceAsync(CancellationToken cancellationToken = default) =>
        await Task.Run(() =>
        {
            EnsureRoot(write: false);
            try
            {
                var drive = new DriveInfo(_root);
                if (!drive.IsReady || drive.TotalSize <= 0)
                {
                    return (HomeCloudFileSpace?)null;
                }

                var total = drive.TotalSize;
                var free = Math.Clamp(drive.AvailableFreeSpace, 0, total);
                return new HomeCloudFileSpace(total - free, total, free);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<HomeCloudFileEntry>> ListAsync(
        string? directory = "",
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => ListCore(directory), cancellationToken).ConfigureAwait(false);

    public async Task<HomeCloudFileDownload> DownloadAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => OpenDownload(path), cancellationToken).ConfigureAwait(false);

    public async Task<HomeCloudFileEntry> UploadAsync(
        string directory,
        string name,
        Stream content,
        long? expectedSize = null,
        DateTimeOffset? modifiedUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureRoot(write: true);
        var logicalDirectory = NormalizeRelativePath(directory, allowRoot: true);
        var validName = ValidateName(name);
        if (expectedSize is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedSize));
        }

        var directoryFull = SafeDirectory(logicalDirectory);
        if (expectedSize is null && content.CanSeek)
        {
            var remaining = content.Length - content.Position;
            if (remaining < 0)
            {
                throw new ArgumentException("Der Stream positioniert hinter seinem Ende.", nameof(content));
            }

            expectedSize = remaining;
        }

        EnsureUploadSize(expectedSize ?? 0);
        EnsureFreeSpace(expectedSize ?? 0);
        var id = Guid.NewGuid().ToString("N");
        var temporaryPath = Path.Combine(directoryFull, TemporaryName(id));
        var temporaryExists = true;
        try
        {
            await using (var temporary = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                await CopyOneShotAsync(temporary, content, expectedSize, cancellationToken).ConfigureAwait(false);
                await temporary.FlushAsync(cancellationToken).ConfigureAwait(false);
                temporary.Flush(flushToDisk: true);
            }

            if (modifiedUtc is { } modified && modified <= DateTimeOffset.UtcNow)
            {
                File.SetLastWriteTimeUtc(temporaryPath, modified.UtcDateTime);
            }

            var finalPath = FinalizeUpload(temporaryPath, logicalDirectory, validName);
            temporaryExists = false;
            return GetEntry(finalPath);
        }
        finally
        {
            if (temporaryExists)
            {
                TryDeleteFile(temporaryPath);
            }
        }
    }

    public async Task<HomeCloudUploadSession> StartUploadAsync(
        string directory,
        string name,
        long size,
        DateTimeOffset? modifiedUtc = null,
        CancellationToken cancellationToken = default,
        string? userId = null) =>
        await Task.Run(
            () => StartUploadCore(directory, name, size, modifiedUtc, userId),
            cancellationToken).ConfigureAwait(false);

    public async Task<HomeCloudUploadProgress> AppendUploadAsync(
        string uploadId,
        long offset,
        Stream content,
        CancellationToken cancellationToken = default,
        string? userId = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ValidateUploadId(uploadId);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (!TryEnterUpload(uploadId))
        {
            throw new HomeCloudUploadBusyException("Upload läuft bereits.");
        }

        try
        {
            return await AppendUploadCoreAsync(uploadId, offset, content, cancellationToken, userId).ConfigureAwait(false);
        }
        finally
        {
            ExitUpload(uploadId);
        }
    }

    public async Task CancelUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default,
        string? userId = null)
    {
        ValidateUploadId(uploadId);
        if (!TryEnterUpload(uploadId))
        {
            throw new HomeCloudUploadBusyException("Upload läuft bereits.");
        }

        try
        {
            await Task.Run(() => CancelUploadCore(uploadId, userId), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitUpload(uploadId);
        }
    }

    public async Task<HomeCloudFileEntry> CreateDirectoryAsync(
        string directory,
        string name,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => CreateDirectoryCore(directory, name), cancellationToken).ConfigureAwait(false);

    public async Task<HomeCloudFileEntry> RenameAsync(
        string path,
        string newName,
        bool confirmed = false,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => RenameCore(path, newName, confirmed), cancellationToken).ConfigureAwait(false);

    public async Task DeleteAsync(
        string path,
        bool confirmed = false,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => DeleteCore(path, confirmed), cancellationToken).ConfigureAwait(false);

    public async Task<HomeCloudFileEntry> MoveAsync(
        string path,
        string targetDirectory,
        bool confirmed = false,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => MoveCore(path, targetDirectory, confirmed), cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<HomeCloudTrashEntry>> ListTrashAsync(
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => ListTrashCore(), cancellationToken).ConfigureAwait(false);

    public async Task<HomeCloudFileEntry> RestoreAsync(
        string id,
        bool confirmed = false,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => RestoreCore(id, confirmed), cancellationToken).ConfigureAwait(false);

    public async Task DeleteForeverAsync(
        string id,
        bool confirmed = false,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() => DeleteForeverCore(id, confirmed), cancellationToken).ConfigureAwait(false);

    public async Task<int> EmptyTrashAsync(
        IEnumerable<string> ids,
        bool confirmed = false,
        CancellationToken cancellationToken = default) =>
        await Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(ids);
            var count = 0;
            foreach (var id in ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
            {
                DeleteForeverCore(id, confirmed);
                count++;
            }

            return count;
        }, cancellationToken).ConfigureAwait(false);

    private IReadOnlyList<HomeCloudFileEntry> ListCore(string? directory)
    {
        EnsureRoot(write: false);
        var logicalDirectory = NormalizeRelativePath(directory, allowRoot: true);
        var directoryFull = SafeDirectory(logicalDirectory);
        var result = new List<HomeCloudFileEntry>();

        foreach (var info in new DirectoryInfo(directoryFull).EnumerateFileSystemInfos())
        {
            if (IsHiddenName(info.Name, logicalDirectory.Length == 0) || IsLinkOrReparsePoint(info))
            {
                continue;
            }

            var childPath = CombineLogical(logicalDirectory, info.Name);
            try
            {
                result.Add(ToEntry(info, childPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ein zwischen Auflisten und Stat verschwundenes Element wird übersprungen.
            }
        }

        return result
            .OrderBy(entry => entry.IsDirectory ? 0 : 1)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private HomeCloudFileDownload OpenDownload(string path)
    {
        EnsureRoot(write: false);
        var logicalPath = NormalizeRelativePath(path, allowRoot: false);
        var fullPath = SafePath(logicalPath, leafMustExist: true);
        var info = GetExistingInfo(fullPath);
        if (info is not FileInfo)
        {
            throw new FileNotFoundException("Der angeforderte Pfad ist kein regulärer Datei-Eintrag.", logicalPath);
        }

        var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            // Die Prüfung nach dem Öffnen erkennt einen zwischen beiden Schritten ersetzten Link.
            EnsureNoSymlinks(logicalPath, leafMustExist: true);
            var openedInfo = new FileInfo(fullPath);
            if (!openedInfo.Exists || IsLinkOrReparsePoint(openedInfo))
            {
                throw new FileNotFoundException("Die Datei wurde während des Öffnens ersetzt.", logicalPath);
            }

            var entry = new HomeCloudFileEntry(
                info.Name,
                logicalPath,
                IsDirectory: false,
                stream.Length,
                new DateTimeOffset(openedInfo.LastWriteTimeUtc));
            return new HomeCloudFileDownload(stream, entry);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private HomeCloudFileEntry CreateDirectoryCore(string directory, string name)
    {
        EnsureRoot(write: true);
        var logicalDirectory = NormalizeRelativePath(directory, allowRoot: true);
        var validName = ValidateName(name);
        var directoryFull = SafeDirectory(logicalDirectory);
        var logicalPath = CombineLogical(logicalDirectory, validName);
        var fullPath = Path.Combine(directoryFull, validName);
        EnsureContained(fullPath, allowRoot: false);
        EnsureNoSymlinks(logicalPath, leafMustExist: false);
        if (PathExists(fullPath))
        {
            throw new IOException($"Der Eintrag '{logicalPath}' existiert bereits.");
        }

        Directory.CreateDirectory(fullPath);
        EnsureNoSymlinks(logicalPath, leafMustExist: true);
        return GetEntry(logicalPath);
    }

    private HomeCloudFileEntry RenameCore(string path, string newName, bool confirmed)
    {
        EnsureRoot(write: true);
        var logicalPath = NormalizeRelativePath(path, allowRoot: false);
        var validName = ValidateName(newName);
        if (!confirmed && AffectsProtected(logicalPath))
        {
            throw new UnauthorizedAccessException("Für diese geschützte Änderung ist confirmed: true erforderlich.");
        }

        var sourceFull = SafePath(logicalPath, leafMustExist: true);
        var sourceInfo = GetExistingInfo(sourceFull);
        var logicalDirectory = ParentLogical(logicalPath);
        var directoryFull = SafeDirectory(logicalDirectory);
        var targetPath = CombineLogical(logicalDirectory, validName);
        if (string.Equals(logicalPath, targetPath, StringComparison.Ordinal))
        {
            return GetEntry(logicalPath);
        }

        var targetFull = Path.Combine(directoryFull, validName);
        EnsureContained(targetFull, allowRoot: false);
        EnsureNoSymlinks(targetPath, leafMustExist: false);
        if (PathExists(targetFull))
        {
            throw new IOException($"Das Ziel '{targetPath}' existiert bereits; es wird nicht überschrieben.");
        }

        if (sourceInfo is DirectoryInfo)
        {
            Directory.Move(sourceFull, targetFull);
        }
        else
        {
            File.Move(sourceFull, targetFull, overwrite: false);
        }

        return GetEntry(targetPath);
    }

    private HomeCloudFileEntry MoveCore(string path, string targetDirectory, bool confirmed)
    {
        EnsureRoot(write: true);
        var logicalPath = NormalizeRelativePath(path, allowRoot: false);
        var logicalTargetDirectory = NormalizeRelativePath(targetDirectory, allowRoot: true);
        if (!confirmed &&
            (AffectsProtected(logicalPath) || AffectsProtected(logicalTargetDirectory)))
        {
            throw new UnauthorizedAccessException("Für diese geschützte Änderung ist confirmed: true erforderlich.");
        }

        var sourceFull = SafePath(logicalPath, leafMustExist: true);
        var sourceInfo = GetExistingInfo(sourceFull);
        if (sourceInfo is DirectoryInfo &&
            (string.Equals(logicalPath, logicalTargetDirectory, _pathComparison) ||
             logicalTargetDirectory.StartsWith(logicalPath + "/", _pathComparison)))
        {
            throw new ArgumentException("Ein Ordner kann nicht in sich selbst verschoben werden.", nameof(targetDirectory));
        }

        var targetDirectoryFull = SafeDirectory(logicalTargetDirectory);
        if (sourceInfo is DirectoryInfo && IsAncestor(sourceFull, targetDirectoryFull))
        {
            throw new ArgumentException("Ein Ordner kann nicht in sich selbst verschoben werden.", nameof(targetDirectory));
        }

        var targetPath = CombineLogical(logicalTargetDirectory, sourceInfo.Name);
        var targetFull = Path.Combine(targetDirectoryFull, sourceInfo.Name);
        EnsureContained(targetFull, allowRoot: false);
        EnsureNoSymlinks(targetPath, leafMustExist: false);
        if (PathsEqual(sourceFull, targetFull))
        {
            return GetEntry(logicalPath);
        }

        var finalPath = FinalizeUpload(sourceFull, logicalTargetDirectory, sourceInfo.Name,
            sourceInfo is DirectoryInfo);
        return GetEntry(finalPath);
    }

    private void DeleteCore(string path, bool confirmed)
    {
        EnsureRoot(write: true);
        var logicalPath = NormalizeRelativePath(path, allowRoot: false);
        if (!confirmed && AffectsProtected(logicalPath))
        {
            throw new UnauthorizedAccessException("Für diese geschützte Änderung ist confirmed: true erforderlich.");
        }

        var sourceFull = SafePath(logicalPath, leafMustExist: true);
        var sourceInfo = GetExistingInfo(sourceFull);
        var isDirectory = sourceInfo is DirectoryInfo;
        var size = isDirectory ? 0 : ((FileInfo)sourceInfo).Length;
        EnsureInternalDirectory(TrashDirectory);
        var trashRoot = Path.Combine(_root, InternalDirectory, "trash");
        var trashFolder = Path.Combine(trashRoot, Guid.NewGuid().ToString("N"));
        EnsureContained(trashFolder, allowRoot: false);
        RejectLink(trashFolder);
        Directory.CreateDirectory(trashFolder);
        var metadataPath = Path.Combine(trashFolder, "info.json");
        var itemPath = Path.Combine(trashFolder, "item");

        try
        {
            WriteNewJson(metadataPath, new TrashMetadata(
                logicalPath,
                isDirectory,
                size,
                DateTimeOffset.UtcNow));
            if (isDirectory)
            {
                Directory.Move(sourceFull, itemPath);
            }
            else
            {
                File.Move(sourceFull, itemPath, overwrite: false);
            }
        }
        catch
        {
            // Nur das leere Fach wird aufgeräumt; ein bereits verschobenes Element bleibt im Papierkorb.
            TryDeleteFile(metadataPath);
            TryDeleteDirectory(trashFolder);
            throw;
        }
    }

    private IReadOnlyList<HomeCloudTrashEntry> ListTrashCore()
    {
        EnsureRoot(write: false);
        var trashRoot = FindInternalDirectory(TrashDirectory);
        if (trashRoot is null)
        {
            return [];
        }

        var result = new List<HomeCloudTrashEntry>();
        foreach (var folder in new DirectoryInfo(trashRoot).EnumerateDirectories())
        {
            if (IsLinkOrReparsePoint(folder) || !IsTrashId(folder.Name))
            {
                continue;
            }

            try
            {
                result.Add(ReadTrashEntry(folder.FullName, folder.Name));
            }
            catch (Exception exception) when (exception is IOException
                                               or UnauthorizedAccessException
                                               or ArgumentException
                                               or InvalidDataException
                                               or JsonException)
            {
                // Ein unvollständiges oder verändertes Fach wird nicht als wiederherstellbarer Eintrag angezeigt.
            }
        }

        return result
            .OrderByDescending(entry => entry.DeletedUtc)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private HomeCloudFileEntry RestoreCore(string id, bool confirmed)
    {
        EnsureRoot(write: true);
        var trashFolder = GetTrashFolder(id);
        var metadata = ReadTrashMetadata(trashFolder);
        var originalPath = NormalizeRelativePath(metadata.Path, allowRoot: false);
        if (!confirmed && AffectsProtected(originalPath))
        {
            throw new UnauthorizedAccessException("Für diese geschützte Änderung ist confirmed: true erforderlich.");
        }

        var itemPath = Path.Combine(trashFolder, "item");
        RejectLink(itemPath);
        var itemInfo = GetExistingInfo(itemPath);
        if ((itemInfo is DirectoryInfo) != metadata.IsDirectory)
        {
            throw new InvalidDataException("Die Trash-Metadaten passen nicht zum gespeicherten Eintrag.");
        }

        var logicalDirectory = ParentLogical(originalPath);
        EnsureDirectoryTree(logicalDirectory);
        var finalPath = FinalizeUpload(itemPath, logicalDirectory, LogicalLeafName(originalPath),
            itemInfo is DirectoryInfo);

        TryDeleteFile(Path.Combine(trashFolder, "info.json"));
        TryDeleteDirectory(trashFolder);
        return GetEntry(finalPath);
    }

    private void DeleteForeverCore(string id, bool confirmed)
    {
        EnsureRoot(write: true);
        var trashFolder = GetTrashFolder(id);
        var metadata = ReadTrashMetadata(trashFolder);
        var originalPath = NormalizeRelativePath(metadata.Path, allowRoot: false);
        if (!confirmed && AffectsProtected(originalPath))
        {
            throw new UnauthorizedAccessException("Für diese geschützte Änderung ist confirmed: true erforderlich.");
        }

        var itemPath = Path.Combine(trashFolder, "item");
        RejectLink(itemPath);
        var itemInfo = GetExistingInfo(itemPath);
        if ((itemInfo is DirectoryInfo) != metadata.IsDirectory)
        {
            throw new InvalidDataException("Die Trash-Metadaten passen nicht zum gespeicherten Eintrag.");
        }

        if (itemInfo is DirectoryInfo)
        {
            // Directory.Delete rekursiv löscht verlinkte Untereinträge nicht als Zielpfade außerhalb des Roots.
            Directory.Delete(itemPath, recursive: true);
        }
        else
        {
            File.Delete(itemPath);
        }

        File.Delete(Path.Combine(trashFolder, "info.json"));
        Directory.Delete(trashFolder);
    }

    private HomeCloudUploadSession StartUploadCore(
        string directory,
        string name,
        long size,
        DateTimeOffset? modifiedUtc,
        string? userId)
    {
        EnsureRoot(write: true);
        if (size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        var logicalDirectory = NormalizeRelativePath(directory, allowRoot: true);
        var validName = ValidateName(name);
        EnsureUploadSize(size);
        _ = SafeDirectory(logicalDirectory);
        EnsureInternalDirectory(UploadsDirectory);
        RemoveStaleUploads();

        var id = CreateUploadId(userId, logicalDirectory, validName, size, modifiedUtc);
        if (!TryEnterUpload(id))
        {
            throw new HomeCloudUploadBusyException("Upload läuft bereits.");
        }

        var temporaryPath = DataPath(id);
        var metadataPath = MetadataPath(id);
        var createdTemporary = false;
        try
        {
            long offset = 0;
            if (File.Exists(metadataPath))
            {
                var metadata = ReadUploadMetadata(id, userId);
                if (!SameUpload(metadata, logicalDirectory, validName, size, modifiedUtc))
                {
                    throw new InvalidDataException("Die Upload-Session passt nicht zur erneuten Anfrage.");
                }

                temporaryPath = ExistingUploadDataPath(id, metadata.Directory) ?? temporaryPath;
            }

            if (File.Exists(temporaryPath))
            {
                RejectLink(temporaryPath);
                offset = new FileInfo(temporaryPath).Length;
            }

            if (offset > size)
            {
                throw new InvalidDataException("Die vorhandene Teildatei ist größer als die deklarierte Upload-Größe.");
            }

            EnsureFreeSpace(size - offset);
            if (!File.Exists(temporaryPath))
            {
                using (var temporary = new FileStream(
                           temporaryPath,
                           FileMode.CreateNew,
                           FileAccess.Write,
                           FileShare.None))
                {
                    temporary.Flush(flushToDisk: true);
                }

                createdTemporary = true;
            }

            WriteJson(metadataPath, new UploadMetadata
            {
                UserId = userId ?? "",
                Directory = logicalDirectory,
                Name = validName,
                Size = size,
                ModifiedUtc = modifiedUtc,
            });
            return new HomeCloudUploadSession(id, offset, logicalDirectory, validName, size);
        }
        catch
        {
            if (createdTemporary)
            {
                TryDeleteFile(temporaryPath);
            }

            throw;
        }
        finally
        {
            ExitUpload(id);
        }
    }

    private async Task<HomeCloudUploadProgress> AppendUploadCoreAsync(
        string uploadId,
        long offset,
        Stream content,
        CancellationToken cancellationToken,
        string? userId)
    {
        EnsureRoot(write: true);
        var metadata = ReadUploadMetadata(uploadId, userId);
        _ = SafeDirectory(metadata.Directory);
        var temporaryPath = ExistingUploadDataPath(uploadId, metadata.Directory) ?? DataPath(uploadId);
        RejectLink(temporaryPath);
        if (!File.Exists(temporaryPath))
        {
            throw new FileNotFoundException("Die Upload-Teildatei wurde nicht gefunden.", temporaryPath);
        }

        if (offset > metadata.Size)
        {
            throw new InvalidDataException("Der Upload-Offset liegt hinter der deklarierten Größe.");
        }

        EnsureFreeSpace(metadata.Size - offset);
        FileStream? temporary = null;
        try
        {
            temporary = new FileStream(
                temporaryPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (temporary.Length != offset || temporary.Length > metadata.Size)
            {
                throw new InvalidDataException(
                    $"Der Upload-Offset passt nicht: erwartet {offset}, tatsächlich {temporary.Length}.");
            }

            temporary.Position = offset;
            var remaining = metadata.Size - offset;
            var copied = await CopyAtMostAsync(temporary, content, remaining, cancellationToken).ConfigureAwait(false);
            var now = offset + copied;
            if (now < metadata.Size)
            {
                await temporary.FlushAsync(cancellationToken).ConfigureAwait(false);
                return new HomeCloudUploadProgress(now, Path: null);
            }

            await temporary.FlushAsync(cancellationToken).ConfigureAwait(false);
            temporary.Flush(flushToDisk: true);
            temporary.Dispose();
            temporary = null;
            if (metadata.ModifiedUtc is { } modified && modified <= DateTimeOffset.UtcNow)
            {
                File.SetLastWriteTimeUtc(temporaryPath, modified.UtcDateTime);
            }

            var finalPath = FinalizeUpload(temporaryPath, metadata.Directory, metadata.Name);
            TryDeleteFile(MetadataPath(uploadId));
            return new HomeCloudUploadProgress(now, finalPath);
        }
        finally
        {
            if (temporary is not null)
            {
                await temporary.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void CancelUploadCore(string uploadId, string? userId)
    {
        EnsureRoot(write: true);
        ValidateUploadId(uploadId);
        var metadata = ReadUploadMetadata(uploadId, userId);
        RejectLink(DataPath(uploadId));
        File.Delete(DataPath(uploadId));
        try
        {
            var legacyPath = Path.Combine(SafeDirectory(metadata.Directory), TemporaryName(uploadId));
            RejectLink(legacyPath);
            File.Delete(legacyPath);
        }
        catch (DirectoryNotFoundException)
        {
            // Der Zielordner kann bereits entfernt sein; die Metadaten werden trotzdem aufgeräumt.
        }

        File.Delete(MetadataPath(uploadId));
    }

    private UploadMetadata ReadUploadMetadata(string uploadId, string? userId)
    {
        ValidateUploadId(uploadId);
        EnsureInternalDirectory(UploadsDirectory);
        var metadataPath = MetadataPath(uploadId);
        RejectLink(metadataPath);
        var info = new FileInfo(metadataPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Die Upload-Session wurde nicht gefunden.", metadataPath);
        }

        if (info.Length > 64 * 1024)
        {
            throw new InvalidDataException("Die Upload-Metadaten sind zu groß.");
        }

        var json = File.ReadAllText(metadataPath, Encoding.UTF8);
        var metadata = JsonSerializer.Deserialize<UploadMetadata>(json, UploadJsonOptions)
            ?? throw new InvalidDataException("Die Upload-Metadaten sind leer.");
        if (metadata.Size < 0)
        {
            throw new InvalidDataException("Die Upload-Größe ist negativ.");
        }

        // Alte Sessions ohne Owner-Angabe sind für HTTP nicht mehr benutzbar.
        // Interne Tests/Alt-Aufrufe ohne Benutzerkontext bleiben lesbar.
        if (!string.IsNullOrEmpty(userId) &&
            (string.IsNullOrEmpty(metadata.UserId) ||
             !string.Equals(metadata.UserId, userId, StringComparison.Ordinal)))
        {
            throw new FileNotFoundException("Die Upload-Session wurde nicht gefunden oder gehört einem anderen Benutzer.",
                metadataPath);
        }

        EnsureUploadSize(metadata.Size);
        metadata.Directory = NormalizeRelativePath(metadata.Directory, allowRoot: true);
        metadata.Name = ValidateName(metadata.Name);
        return metadata;
    }

    private string FinalizeUpload(
        string temporaryPath,
        string logicalDirectory,
        string name,
        bool isDirectory = false)
    {
        var directoryFull = SafeDirectory(logicalDirectory);
        RejectLink(temporaryPath);
        var candidateName = name;
        for (var attempt = 1; attempt <= 1000; attempt++)
        {
            var candidatePath = Path.Combine(directoryFull, candidateName);
            var logicalPath = CombineLogical(logicalDirectory, candidateName);
            EnsureContained(candidatePath, allowRoot: false);
            if (PathExists(candidatePath))
            {
                candidateName = UniqueName(name, attempt + 1, isDirectory);
                continue;
            }

            try
            {
                if (isDirectory)
                {
                    Directory.Move(temporaryPath, candidatePath);
                }
                else
                {
                    File.Move(temporaryPath, candidatePath, overwrite: false);
                }

                return logicalPath;
            }
            catch (IOException) when (PathExists(candidatePath))
            {
                // Ein gleichzeitig angelegter Eintrag wird nicht überschrieben, sondern umgangen.
                candidateName = UniqueName(name, attempt + 1, isDirectory);
            }
        }

        throw new IOException("Es konnte kein freier Zielname gefunden werden.");
    }

    private HomeCloudFileEntry GetEntry(string logicalPath)
    {
        var fullPath = SafePath(logicalPath, leafMustExist: true);
        var info = GetExistingInfo(fullPath);
        return ToEntry(info, logicalPath);
    }

    private string SafeDirectory(string logicalDirectory)
    {
        var fullPath = SafePath(logicalDirectory, leafMustExist: true);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Der Ordner '{logicalDirectory}' wurde nicht gefunden.");
        }

        return fullPath;
    }

    private string SafePath(string logicalPath, bool leafMustExist)
    {
        if (logicalPath.Length == 0)
        {
            EnsureRoot(write: false);
            return _root;
        }

        EnsureNoSymlinks(logicalPath, leafMustExist);
        var fullPath = Path.Combine(_root, logicalPath.Replace('/', Path.DirectorySeparatorChar));
        EnsureContained(fullPath, allowRoot: false);
        return fullPath;
    }

    private void EnsureNoSymlinks(string logicalPath, bool leafMustExist)
    {
        EnsureRoot(write: false);
        var current = _root;
        var parts = logicalPath.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            var info = CreateInfo(current);
            if (IsLinkOrReparsePoint(info))
            {
                throw new FileNotFoundException("Symlinks und Reparse Points sind im Dateibrowser nicht erlaubt.", logicalPath);
            }

            if (!info.Exists)
            {
                if (leafMustExist || index < parts.Length - 1)
                {
                    throw new FileNotFoundException("Der Pfad wurde nicht gefunden.", logicalPath);
                }

                continue;
            }

            if (index < parts.Length - 1 && info is not DirectoryInfo)
            {
                throw new DirectoryNotFoundException($"Ein Zwischeneintrag ist kein Ordner: '{logicalPath}'.");
            }
        }
    }

    private void EnsureRoot(bool write)
    {
        if (write && !_writable)
        {
            throw new UnauthorizedAccessException("Der HomeCloud-Ordner ist schreibgeschützt.");
        }

        var resolved = ResolveConfiguredRoot(_configuredRoot);
        if (!PathsEqual(resolved, _root))
        {
            throw new IOException("Der konfigurierte Root oder ein Symlink davor hat sich geändert.");
        }

        if (!Directory.Exists(_root))
        {
            throw new InvalidOperationException($"Der HomeCloud-Ordner '{_root}' ist nicht verfügbar.");
        }

        var rootInfo = new DirectoryInfo(_root);
        if (IsLinkOrReparsePoint(rootInfo))
        {
            throw new IOException("Der HomeCloud-Root darf kein Symlink oder Reparse Point sein.");
        }

        if (_requireMount && !IsSeparateMount())
        {
            throw new InvalidOperationException("Der HomeCloud-Ordner liegt nicht auf einem eigenen Mount.");
        }
    }

    private bool IsSeparateMount()
    {
        try
        {
            var systemRoot = Path.GetPathRoot(_root);
            if (string.IsNullOrEmpty(systemRoot))
            {
                return false;
            }

            var bestMount = systemRoot;
            foreach (var drive in DriveInfo.GetDrives())
            {
                var mount = Path.GetFullPath(drive.RootDirectory.FullName);
                if (IsAncestor(mount, _root) && mount.Length > bestMount.Length)
                {
                    bestMount = mount;
                }
            }

            return !PathsEqual(bestMount, systemRoot);
        }
        catch
        {
            // Bei unsicherer Mount-Erkennung sperren wir den Bereich, statt still zuzulassen.
            return false;
        }
    }

    private bool IsAncestor(string ancestor, string path)
    {
        var normalizedAncestor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor));
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.Equals(normalizedAncestor, normalizedPath, _pathComparison))
        {
            return true;
        }

        var prefix = normalizedAncestor.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedAncestor
            : normalizedAncestor + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, _pathComparison);
    }

    private bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            _pathComparison);

    private void EnsureContained(string fullPath, bool allowRoot)
    {
        var candidate = Path.GetFullPath(fullPath);
        if (allowRoot && PathsEqual(candidate, _root))
        {
            return;
        }

        var prefix = _root.EndsWith(Path.DirectorySeparatorChar)
            ? _root
            : _root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, _pathComparison))
        {
            throw new ArgumentException("Der Pfad verlässt den konfigurierten HomeCloud-Root.", nameof(fullPath));
        }
    }

    private void EnsureDirectoryTree(string logicalDirectory)
    {
        var current = _root;
        foreach (var part in logicalDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            EnsureContained(current, allowRoot: false);
            var info = CreateInfo(current);
            if (IsLinkOrReparsePoint(info))
            {
                throw new IOException("Elternordner dürfen keine Symlinks oder Reparse Points sein.");
            }

            if (info.Exists)
            {
                if (info is not DirectoryInfo)
                {
                    throw new IOException("Ein Elternpfad ist keine Verzeichnis.");
                }

                continue;
            }

            Directory.CreateDirectory(current);
        }
    }

    private void EnsureInternalDirectory(string logicalDirectory)
    {
        var current = _root;
        foreach (var part in logicalDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var info = CreateInfo(current);
            if (IsLinkOrReparsePoint(info))
            {
                throw new IOException("Interne HomeCloud-Verzeichnisse dürfen keine Symlinks sein.");
            }

            if (info.Exists)
            {
                if (info is not DirectoryInfo)
                {
                    throw new IOException("Ein interner HomeCloud-Pfad ist keine Verzeichnis.");
                }

                continue;
            }

            Directory.CreateDirectory(current);
        }
    }

    private string? FindInternalDirectory(string logicalDirectory)
    {
        var current = _root;
        foreach (var part in logicalDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var info = CreateInfo(current);
            if (IsLinkOrReparsePoint(info))
            {
                throw new IOException("Interne HomeCloud-Verzeichnisse dürfen keine Symlinks sein.");
            }

            if (!info.Exists)
            {
                return null;
            }

            if (info is not DirectoryInfo)
            {
                throw new IOException("Ein interner HomeCloud-Pfad ist keine Verzeichnis.");
            }
        }

        return current;
    }

    private string GetTrashFolder(string id)
    {
        ValidateTrashId(id);
        EnsureInternalDirectory(TrashDirectory);
        var trashRoot = Path.Combine(_root, InternalDirectory, "trash");
        var trashFolder = Path.Combine(trashRoot, id);
        EnsureContained(trashFolder, allowRoot: false);
        var info = GetExistingInfo(trashFolder);
        if (info is not DirectoryInfo)
        {
            throw new IOException("Der Trash-Eintrag ist kein Ordner.");
        }

        return trashFolder;
    }

    private HomeCloudTrashEntry ReadTrashEntry(string trashFolder, string id)
    {
        RejectLink(trashFolder);
        var metadata = ReadTrashMetadata(trashFolder);
        var originalPath = NormalizeRelativePath(metadata.Path, allowRoot: false);
        var itemPath = Path.Combine(trashFolder, "item");
        RejectLink(itemPath);
        var itemInfo = GetExistingInfo(itemPath);
        if ((itemInfo is DirectoryInfo) != metadata.IsDirectory)
        {
            throw new InvalidDataException("Die Trash-Metadaten passen nicht zum gespeicherten Eintrag.");
        }

        var size = metadata.IsDirectory ? 0 : ((FileInfo)itemInfo).Length;
        return new HomeCloudTrashEntry(
            id,
            LogicalLeafName(originalPath),
            originalPath,
            metadata.IsDirectory,
            size,
            metadata.DeletedUtc);
    }

    private static TrashMetadata ReadTrashMetadata(string trashFolder)
    {
        var metadataPath = Path.Combine(trashFolder, "info.json");
        RejectLink(metadataPath);
        var info = new FileInfo(metadataPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Die Trash-Metadaten wurden nicht gefunden.", metadataPath);
        }

        if (info.Length > 64 * 1024)
        {
            throw new InvalidDataException("Die Trash-Metadaten sind zu groß.");
        }

        var json = File.ReadAllText(metadataPath, Encoding.UTF8);
        var metadata = JsonSerializer.Deserialize<TrashMetadata>(json, UploadJsonOptions)
                       ?? throw new InvalidDataException("Die Trash-Metadaten sind leer.");
        if (metadata.Size < 0)
        {
            throw new InvalidDataException("Die Trash-Größe ist negativ.");
        }

        _ = NormalizeRelativePath(metadata.Path, allowRoot: false);
        return metadata;
    }

    private static bool IsTrashId(string? id) =>
        !string.IsNullOrEmpty(id)
        && id.Length == 32
        && id.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    private static void ValidateTrashId(string? id)
    {
        if (!IsTrashId(id))
        {
            throw new ArgumentException("Die Trash-Id ist ungültig.", nameof(id));
        }
    }

    private static string LogicalLeafName(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? path : path[(separator + 1)..];
    }

    private static void RejectLink(string path)
    {
        if (IsLinkOrReparsePoint(CreateInfo(path)))
        {
            throw new IOException($"Der interne Pfad '{path}' ist ein Symlink oder Reparse Point.");
        }
    }

    private bool TryEnterUpload(string uploadId)
    {
        lock (_uploadLockSync)
        {
            return _activeUploads.Add(uploadId);
        }
    }

    private void ExitUpload(string uploadId)
    {
        lock (_uploadLockSync)
        {
            _activeUploads.Remove(uploadId);
        }
    }

    private static string CreateUploadId(
        string? userId,
        string directory,
        string name,
        long size,
        DateTimeOffset? modifiedUtc)
    {
        var modified = modifiedUtc?.ToUnixTimeMilliseconds() ?? 0;
        var input = string.Concat(
            userId ?? "", "\0", directory, "\0", name, "\0",
            size.ToString(System.Globalization.CultureInfo.InvariantCulture), "\0",
            modified.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash[..16]).ToLowerInvariant();
    }

    private static bool SameUpload(
        UploadMetadata metadata,
        string directory,
        string name,
        long size,
        DateTimeOffset? modifiedUtc) =>
        string.Equals(metadata.Directory, directory, StringComparison.Ordinal) &&
        string.Equals(metadata.Name, name, StringComparison.Ordinal) &&
        metadata.Size == size &&
        (metadata.ModifiedUtc?.ToUnixTimeMilliseconds() ?? 0) == (modifiedUtc?.ToUnixTimeMilliseconds() ?? 0);

    private string DataPath(string uploadId) =>
        Path.Combine(_root, InternalDirectory, "uploads", uploadId + ".part");

    private string? ExistingUploadDataPath(string uploadId, string logicalDirectory)
    {
        var central = DataPath(uploadId);
        if (File.Exists(central))
        {
            RejectLink(central);
            return central;
        }

        var legacy = Path.Combine(SafeDirectory(logicalDirectory), TemporaryName(uploadId));
        if (File.Exists(legacy))
        {
            RejectLink(legacy);
            return legacy;
        }

        return null;
    }

    private void WriteJson(string path, object value)
    {
        EnsureContained(path, allowRoot: false);
        RejectLink(path);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private void EnsureFreeSpace(long needed)
    {
        if (needed <= 0) return;
        if (needed > long.MaxValue - ReservedFreeBytes)
        {
            throw new HomeCloudNoSpaceException("Für den Upload ist nicht genug freier Speicherplatz vorhanden.");
        }

        try
        {
            var free = new DriveInfo(_root).AvailableFreeSpace;
            if (free < needed + ReservedFreeBytes)
            {
                throw new HomeCloudNoSpaceException("Für den Upload ist nicht genug freier Speicherplatz vorhanden.");
            }
        }
        catch (HomeCloudNoSpaceException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new IOException("Der freie Speicherplatz konnte nicht ermittelt werden.", exception);
        }
    }

    private void RemoveStaleUploads()
    {
        var uploadRoot = Path.Combine(_root, InternalDirectory, "uploads");
        if (!Directory.Exists(uploadRoot)) return;
        var newest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            foreach (var file in Directory.EnumerateFiles(uploadRoot))
            {
                try
                {
                    var name = Path.GetFileName(file);
                    var separator = name.IndexOf('.');
                    if (separator <= 0) continue;
                    var id = name[..separator];
                    if (id.Length != 32 || id.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))) continue;
                    var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(file));
                    if (!newest.TryGetValue(id, out var current) || modified > current)
                    {
                        newest[id] = modified;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Eine einzeln unlesbare Datei verhindert nicht die übrige Bereinigung.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var (id, modified) in newest)
        {
            if (DateTimeOffset.UtcNow - modified <= UploadRetention || !TryEnterUpload(id)) continue;
            try
            {
                UploadMetadata? metadata = null;
                var metadataPath = MetadataPath(id);
                if (File.Exists(metadataPath))
                {
                    RejectLink(metadataPath);
                    metadata = JsonSerializer.Deserialize<UploadMetadata>(
                        File.ReadAllText(metadataPath, Encoding.UTF8), UploadJsonOptions);
                }

                TryDeleteFile(DataPath(id));
                TryDeleteFile(metadataPath);
                if (metadata is not null)
                {
                    try
                    {
                        var legacy = Path.Combine(SafeDirectory(metadata.Directory), TemporaryName(id));
                        RejectLink(legacy);
                        TryDeleteFile(legacy);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        // Der Zielordner ist für die Bereinigung nicht mehr erreichbar.
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                // Cleanup ist best effort; ein aktiver oder defekter Eintrag bleibt erhalten.
            }
            finally
            {
                ExitUpload(id);
            }
        }
    }

    private void EnsureUploadSize(long size)
    {
        if (size < 0 || size > _maxUploadBytes)
        {
            throw new HomeCloudUploadTooLargeException($"Die Datei überschreitet das Upload-Limit von {_maxUploadBytes} Bytes.");
        }
    }

    private async Task<long> CopyOneShotAsync(
        Stream destination,
        Stream source,
        long? expectedSize,
        CancellationToken cancellationToken)
    {
        var limit = expectedSize ?? _maxUploadBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        long total = 0;
        try
        {
            while (total < limit)
            {
                var remaining = limit - total;
                var request = (int)Math.Min(buffer.Length, remaining);
                if (expectedSize is null && _maxUploadBytes != long.MaxValue && remaining < buffer.Length)
                {
                    // Ein zusätzliches Byte erkennt ein Überschreiten des Limits, ohne es zu schreiben.
                    request = (int)remaining + 1;
                }

                var read = await source.ReadAsync(buffer.AsMemory(0, request), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (read > remaining)
                {
                    throw new InvalidDataException("Der Upload überschreitet das Maximum.");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
            }

            if (expectedSize is not null && total != expectedSize.Value)
            {
                throw new InvalidDataException($"Erwartet wurden {expectedSize.Value} Bytes, erhalten {total}.");
            }

            if (expectedSize is null && _maxUploadBytes != long.MaxValue && total == _maxUploadBytes)
            {
                var extra = await source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                if (extra != 0)
                {
                    throw new InvalidDataException("Der Upload überschreitet das Maximum.");
                }
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<long> CopyAtMostAsync(
        Stream destination,
        Stream source,
        long maximum,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        long total = 0;
        try
        {
            while (total < maximum)
            {
                var request = (int)Math.Min(buffer.Length, maximum - total);
                var read = await source.ReadAsync(buffer.AsMemory(0, request), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string UniqueName(string name, int number, bool isDirectory = false)
    {
        var extension = isDirectory ? "" : Path.GetExtension(name);
        var stem = extension.Length == 0 ? name : name[..^extension.Length];
        var candidate = $"{stem} ({number}){extension}";
        _ = ValidateName(candidate);
        return candidate;
    }

    private static string TemporaryName(string uploadId) => $".homecloud-upload-{uploadId}.part";

    private string MetadataPath(string uploadId) =>
        Path.Combine(_root, InternalDirectory, "uploads", uploadId + ".json");

    private static void WriteNewJson(string path, object value)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value));
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static string NormalizeRelativePath(string? path, bool allowRoot)
    {
        if (path is null)
        {
            path = string.Empty;
        }

        if (path.IndexOf('\0') >= 0 || path.Contains('\\') || path.Contains("//"))
        {
            throw new ArgumentException("Der Pfad enthält ungültige Trennzeichen oder Steuerzeichen.", nameof(path));
        }

        if (path == "/")
        {
            if (allowRoot)
            {
                return string.Empty;
            }

            throw new ArgumentException("Der Root ist kein Datei-Eintrag.", nameof(path));
        }

        if (path.Length > 0 && path[0] == '/')
        {
            path = path[1..];
        }

        if (path.Length > 0 && path[^1] == '/')
        {
            path = path[..^1];
        }

        if (path.Length == 0)
        {
            if (allowRoot)
            {
                return string.Empty;
            }

            throw new ArgumentException("Ein Datei-Eintrag ist erforderlich.", nameof(path));
        }

        var parts = path.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length == 0 || part is "." or ".." || part.Contains(':') || part.Any(char.IsControl))
            {
                throw new ArgumentException("Traversal, leere oder ungültige Pfadsegmente sind nicht erlaubt.", nameof(path));
            }

            if (IsHiddenName(part, index == 0))
            {
                throw new FileNotFoundException("Versteckte Einträge sind im Dateibrowser nicht erreichbar.", path);
            }
        }

        return string.Join('/', parts);
    }

    private static string ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name)
            || Encoding.UTF8.GetByteCount(name) > MaximumNameBytes
            || name[0] == '.'
            || name[^1] == '.'
            || name.Trim() != name
            || name.Equals("lost+found", StringComparison.OrdinalIgnoreCase)
            || name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
        {
            throw new ArgumentException("Der Name ist leer, zu lang, versteckt oder enthält unzulässige Zeichen.", nameof(name));
        }

        return name;
    }

    private static bool IsHiddenName(string name, bool topLevel) =>
        name.StartsWith('.') || topLevel && name.Equals("lost+found", StringComparison.OrdinalIgnoreCase);

    private static string CombineLogical(string directory, string name) =>
        directory.Length == 0 ? name : directory + "/" + name;

    private static string ParentLogical(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? string.Empty : path[..separator];
    }

    private string[] NormalizeProtected(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var path in paths)
        {
            var normalized = NormalizeRelativePath(path, allowRoot: false);
            result.Add(normalized);
        }

        return result.ToArray();
    }

    private bool AffectsProtected(string logicalPath)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        foreach (var folder in _protected)
        {
            if (string.Equals(logicalPath, folder, comparison)
                || logicalPath.StartsWith(folder + "/", comparison)
                || folder.StartsWith(logicalPath + "/", comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static long ToUploadBytes(long gigabytes)
    {
        if (gigabytes == 0)
        {
            return long.MaxValue;
        }

        try
        {
            return checked(gigabytes * BytesPerGigabyte);
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(nameof(gigabytes), "MaxUploadGB ist zu groß.");
        }
    }

    private static void ValidateUploadId(string uploadId)
    {
        if (string.IsNullOrEmpty(uploadId)
            || uploadId.Length != 32
            || uploadId.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
        {
            throw new ArgumentException("Die Upload-Id ist ungültig.", nameof(uploadId));
        }
    }

    private static FileSystemInfo CreateInfo(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);

    private static FileSystemInfo GetExistingInfo(string path)
    {
        var info = CreateInfo(path);
        if (!info.Exists || IsLinkOrReparsePoint(info))
        {
            throw new FileNotFoundException("Der Eintrag wurde nicht gefunden oder ist ein Symlink.", path);
        }

        return info;
    }

    private static HomeCloudFileEntry ToEntry(FileSystemInfo info, string logicalPath)
    {
        var isDirectory = info is DirectoryInfo;
        var size = isDirectory ? 0 : ((FileInfo)info).Length;
        return new HomeCloudFileEntry(
            info.Name,
            logicalPath,
            isDirectory,
            size,
            new DateTimeOffset(info.LastWriteTimeUtc));
    }

    private static bool IsLinkOrReparsePoint(FileSystemInfo info)
    {
        try
        {
            if (info.LinkTarget is not null)
            {
                return true;
            }

            var attributes = info.Attributes;
            return (int)attributes != -1 && (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            // Unklare Dateisystemfehler werden als unsicher behandelt.
            return true;
        }
    }

    private static bool PathExists(string path)
    {
        var info = CreateInfo(path);
        if (info.Exists)
        {
            return true;
        }

        try
        {
            if (info.LinkTarget is not null)
            {
                return true;
            }

            var attributes = info.Attributes;
            return (int)attributes != -1;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static string ResolveConfiguredRoot(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return fullPath;
        }

        var relative = Path.GetRelativePath(root, fullPath);
        if (relative == ".")
        {
            return fullPath;
        }

        var current = root;
        var parts = relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            try
            {
                var target = CreateInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                {
                    current = target.FullName;
                }
            }
            catch (FileNotFoundException)
            {
                // Der Root wird bei der nächsten Operation als nicht vorhanden gemeldet.
            }
            catch (DirectoryNotFoundException)
            {
                // Der Root wird bei der nächsten Operation als nicht vorhanden gemeldet.
            }
        }

        return Path.GetFullPath(current);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup ist best effort; der ursprüngliche Fehler bleibt wichtig.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup ist best effort; der ursprüngliche Fehler bleibt wichtig.
        }
    }

    private sealed class UploadMetadata
    {
        public string UserId { get; set; } = string.Empty;
        public string Directory { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long Size { get; set; }
        public DateTimeOffset? ModifiedUtc { get; set; }
    }

    private sealed record TrashMetadata(
        string Path,
        bool IsDirectory,
        long Size,
        DateTimeOffset DeletedUtc);
}
