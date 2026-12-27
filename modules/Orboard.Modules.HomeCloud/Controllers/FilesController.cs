using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>
/// Browser und HTTP-Endpunkte für den gemeinsamen HomeCloud-Dateibereich.
/// Alle Pfade werden ausschließlich durch <see cref="IFileService"/> validiert.
/// </summary>
[Route("files")]
[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class FilesController : Controller
{
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");
    private static readonly string[] SizeUnits = ["Byte", "kB", "MB", "GB", "TB"];

    // Nur diese Typen werden inline angezeigt. HTML, SVG und alle übrigen Typen
    // werden als Download ausgeliefert, damit keine Skripte im Browser laufen.
    private static readonly IReadOnlyDictionary<string, string> InlineTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".avif"] = "image/avif",
            [".bmp"] = "image/bmp",
            [".pdf"] = "application/pdf",
            [".txt"] = "text/plain; charset=utf-8",
            [".md"] = "text/plain; charset=utf-8",
            [".log"] = "text/plain; charset=utf-8",
            [".csv"] = "text/plain; charset=utf-8",
            [".json"] = "text/plain; charset=utf-8",
            [".srt"] = "text/plain; charset=utf-8",
            [".mp4"] = "video/mp4",
            [".m4v"] = "video/mp4",
            [".webm"] = "video/webm",
            [".mov"] = "video/quicktime",
            [".mkv"] = "video/x-matroska",
            [".mp3"] = "audio/mpeg",
            [".m4a"] = "audio/mp4",
            [".ogg"] = "audio/ogg",
            [".opus"] = "audio/ogg",
            [".flac"] = "audio/flac",
            [".wav"] = "audio/wav",
        };

    private readonly IFileService _files;
    private readonly IAntiforgery _antiforgery;
    private readonly HomeCloudFileOptions _options;

    public FilesController(IFileService files, IConfiguration configuration, IAntiforgery antiforgery)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _antiforgery = antiforgery ?? throw new ArgumentNullException(nameof(antiforgery));
        _options = configuration.GetSection("HomeCloud:Files").Get<HomeCloudFileOptions>()
                   ?? new HomeCloudFileOptions();
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] string? dir, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        return View("Index", await BuildModelAsync(dir ?? "", user, cancellationToken));
    }

    [HttpGet("list")]
    public async Task<IActionResult> List([FromQuery] string? dir, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        return PartialView("List", await BuildModelAsync(dir ?? "", user, cancellationToken));
    }

    [HttpGet("raw")]
    public async Task<IActionResult> Raw(
        [FromQuery] string? path,
        [FromQuery] string? download,
        CancellationToken cancellationToken)
    {
        _ = HomeCloudUser.Current(User);
        if (string.IsNullOrWhiteSpace(path))
        {
            return TextError(StatusCodes.Status400BadRequest, "Es wurde kein Dateipfad angegeben.");
        }

        try
        {
            var opened = await _files.DownloadAsync(path, cancellationToken);
            InlineTypes.TryGetValue(Path.GetExtension(opened.Info.Name), out var mappedType);
            var inline = string.IsNullOrEmpty(download) && mappedType is not null;
            var contentType = inline ? mappedType! : "application/octet-stream";

            // FileStreamResult streamt und disposed nicht selbst zuverlässig in allen
            // Hosting-Szenarien. Die Response disposed das Download-Objekt danach.
            Response.RegisterForDispose(opened);
            Response.Headers["Content-Disposition"] = ContentDisposition(inline ? "inline" : "attachment", opened.Info.Name);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Cache-Control"] = "private, no-cache";
            return new FileStreamResult(opened.Stream, contentType) { EnableRangeProcessing = true };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ErrorResult(exception);
        }
    }

    [HttpPost("mkdir")]
    public async Task<IActionResult> Mkdir([FromForm] FilesDirectoryRequest? input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (input is null || string.IsNullOrWhiteSpace(input.Name))
        {
            return TextError(StatusCodes.Status400BadRequest, "Bitte einen Ordnernamen angeben.");
        }

        var name = input.Name.Trim();
        var directory = input.Dir ?? "";
        try
        {
            await _files.CreateDirectoryAsync(directory, name, cancellationToken);
            return await ListResultAsync(directory, user, $"Ordner „{name}“ angelegt.", null, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await ListResultAsync(directory, user, null, Describe(exception).Message, cancellationToken);
        }
    }

    [HttpPost("ask")]
    public async Task<IActionResult> Ask([FromForm] FilesAskRequest? input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (input is null || string.IsNullOrWhiteSpace(input.Action))
        {
            return TextError(StatusCodes.Status400BadRequest, "Es wurde keine Aktion angegeben.");
        }

        var directory = input.Dir ?? "";
        var paths = input.Path?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        if (paths.Length == 0)
        {
            return await ListResultAsync(directory, user, null, "Bitte zuerst etwas auswählen.", cancellationToken);
        }

        if (input.Action == "rename" && paths.Length != 1)
        {
            return await ListResultAsync(directory, user, null,
                "Zum Umbenennen bitte genau einen Eintrag auswählen.", cancellationToken);
        }

        if (input.Action is not ("rename" or "move" or "delete"))
        {
            return NotFound();
        }

        try
        {
            // Validiert auch den Ausgangsordner, bevor der Bestätigungsdialog
            // mit Pfaden und Ordnerinhalten gefüllt wird.
            _ = await _files.ListAsync(directory, cancellationToken);
            var model = new FilesAskViewModel
            {
                Action = input.Action,
                Dir = directory,
                Paths = paths,
                Names = paths.Select(LeafName).ToArray(),
                Protected = paths.Any(_files.IsProtected),
                AntiForgeryToken = _antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? "",
            };
            if (input.Action == "rename")
            {
                model.Name = string.IsNullOrWhiteSpace(input.Name) ? model.Names[0] : input.Name.Trim();
            }
            else if (input.Action == "move")
            {
                var destination = input.Dest?.LastOrDefault() ?? directory;
                model.Dest = destination;
                model.Here = string.Equals(destination, directory, StringComparison.Ordinal);
                model.Crumbs = BuildBreadcrumbs(destination);
                var entries = await _files.ListAsync(destination, cancellationToken);
                model.Folders = entries
                    .Where(entry => entry.IsDirectory && !paths.Contains(entry.Path, StringComparer.Ordinal))
                    .Select(ToEntry)
                    .ToArray();
            }

            return PartialView("Ask", model);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ErrorResult(exception);
        }
    }

    [HttpPut("rename")]
    [HttpPost("rename")]
    public async Task<IActionResult> Rename(FilesRenameRequest? input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (input is null || string.IsNullOrWhiteSpace(input.Path) || string.IsNullOrWhiteSpace(input.Name))
        {
            return TextError(StatusCodes.Status400BadRequest, "Zum Umbenennen werden Pfad und neuer Name benötigt.");
        }

        var name = input.Name.Trim();
        var directory = input.Dir ?? "";
        try
        {
            await _files.RenameAsync(input.Path, name, IsConfirmed(input.Confirmed), cancellationToken);
            return await ListResultAsync(directory, user, $"Umbenannt in „{name}“.", null, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await ListResultAsync(directory, user, null, Describe(exception).Message, cancellationToken);
        }
    }

    [HttpPut("move")]
    [HttpPost("move")]
    public async Task<IActionResult> Move([FromForm] FilesMoveRequest? input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var paths = input?.Path?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        if (paths.Length == 0)
        {
            return TextError(StatusCodes.Status400BadRequest, "Bitte mindestens einen Eintrag auswählen.");
        }

        var directory = input!.Dir ?? "";
        var targetDirectory = input.Dest ?? directory;
        var confirmed = IsConfirmed(input.Confirmed);
        var count = 0;
        var problems = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                await _files.MoveAsync(path, targetDirectory, confirmed, cancellationToken);
                count++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                problems.Add($"„{LeafName(path)}“: {Describe(exception).Message}");
            }
        }

        var notice = count == 0
            ? null
            : $"{count} {(count == 1 ? "Eintrag" : "Einträge")} verschoben.";
        return await ListResultAsync(
            directory,
            user,
            notice,
            string.Join(" ", problems),
            cancellationToken);
    }

    [HttpDelete("delete")]
    [HttpPost("delete")]
    public async Task<IActionResult> Delete(FilesDeleteRequest? input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var paths = input?.Path?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        if (paths.Length == 0)
        {
            return TextError(StatusCodes.Status400BadRequest, "Bitte mindestens einen Eintrag auswählen.");
        }

        var directory = input!.Dir ?? "";
        var confirmed = IsConfirmed(input.Confirmed);
        var count = 0;
        var problems = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                await _files.DeleteAsync(path, confirmed, cancellationToken);
                count++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                problems.Add($"„{LeafName(path)}“: {Describe(exception).Message}");
            }
        }

        var notice = count == 0
            ? null
            : $"{count} {(count == 1 ? "Eintrag" : "Einträge")} in den Papierkorb gelegt.";
        return await ListResultAsync(
            directory,
            user,
            notice,
            string.Join(" ", problems),
            cancellationToken);
    }

    [HttpGet("trash")]
    public async Task<IActionResult> Trash(CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        return View("Trash", await BuildTrashModelAsync(user, cancellationToken));
    }

    [HttpGet("trash/list")]
    public async Task<IActionResult> TrashList(CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        return PartialView("TrashList", await BuildTrashModelAsync(user, cancellationToken));
    }

    [HttpPost("restore")]
    [HttpPut("restore")]
    public async Task<IActionResult> Restore([FromForm] FilesTrashRequest? input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (input is null || string.IsNullOrWhiteSpace(input.Id))
        {
            return TextError(StatusCodes.Status400BadRequest, "Es wurde keine Trash-ID angegeben.");
        }

        try
        {
            var entry = await _files.RestoreAsync(
                input.Id,
                IsConfirmed(input.Confirmed),
                cancellationToken);
            return await TrashListResultAsync(
                user,
                $"„{entry.Name}“ wurde wiederhergestellt.",
                null,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await TrashListResultAsync(
                user,
                null,
                Describe(exception).Message,
                cancellationToken);
        }
    }

    [HttpDelete("trash/{id}")]
    [HttpPost("trash/{id}")]
    [HttpDelete("trash")]
    [HttpPost("trash")]
    public async Task<IActionResult> DeleteForever(
        string? id,
        [FromForm] FilesTrashRequest? input,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var trashId = !string.IsNullOrWhiteSpace(id) ? id : input?.Id;
        if (string.IsNullOrWhiteSpace(trashId))
        {
            return TextError(StatusCodes.Status400BadRequest, "Es wurde keine Trash-ID angegeben.");
        }

        try
        {
            await _files.DeleteForeverAsync(
                trashId,
                IsConfirmed(input?.Confirmed),
                cancellationToken);
            return await TrashListResultAsync(
                user,
                "Der Eintrag wurde endgültig gelöscht.",
                null,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await TrashListResultAsync(
                user,
                null,
                Describe(exception).Message,
                cancellationToken);
        }
    }

    [HttpPost("trash/empty")]
    public async Task<IActionResult> EmptyTrash(
        [FromForm] FilesEmptyTrashRequest? input,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var ids = input?.Ids?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        if (ids.Length == 0)
        {
            return TextError(StatusCodes.Status400BadRequest, "Es wurde keine Trash-ID angegeben.");
        }

        try
        {
            var count = await _files.EmptyTrashAsync(ids, IsConfirmed(input?.Confirmed), cancellationToken);
            return await TrashListResultAsync(
                user,
                $"{count} {(count == 1 ? "Eintrag" : "Einträge")} endgültig gelöscht.",
                null,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await TrashListResultAsync(
                user,
                null,
                Describe(exception).Message,
                cancellationToken);
        }
    }

    /// <summary>Einmal-Upload als multipart/form-data für Browser ohne Upload-JavaScript.</summary>
    [HttpPost("upload")]
    [RequestSizeLimit(long.MaxValue)]
    [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
    public async Task<IActionResult> Upload([FromForm] FilesUploadRequest? input, CancellationToken cancellationToken)
    {
        _ = HomeCloudUser.Current(User);
        if (input?.File is not { } file)
        {
            return TextError(StatusCodes.Status400BadRequest, "Bitte eine Datei auswählen.");
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? file.FileName : input.Name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return TextError(StatusCodes.Status400BadRequest, "Bitte einen Dateinamen angeben.");
        }

        var directory = input.Dir ?? "";
        try
        {
            await using var content = file.OpenReadStream();
            var entry = await _files.UploadAsync(
                directory,
                name,
                content,
                expectedSize: file.Length,
                cancellationToken: cancellationToken);
            if (Request.Headers.ContainsKey("HX-Request") ||
                string.Equals(Request.Query["format"].ToString(), "json", StringComparison.OrdinalIgnoreCase))
            {
                return Json(new { path = entry.Path, name = entry.Name, size = entry.Size });
            }

            return RedirectToAction(nameof(Index), new { dir = directory });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ErrorResult(exception);
        }
    }

    /// <summary>Startet die vom vorhandenen files.js verwendete resumierbare Upload-Session.</summary>
    [HttpPost("uploads")]
    public async Task<IActionResult> StartUpload(
        [FromBody] FilesUploadStartRequest? input,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (input is null)
        {
            return TextError(StatusCodes.Status400BadRequest, "Ungültige Upload-Anfrage.");
        }

        try
        {
            var modified = ParseModified(input.Modified);
            var session = await _files.StartUploadAsync(
                input.Dir ?? "",
                input.Name,
                input.Size,
                modified,
                cancellationToken,
                user.Id);
            return Json(new { id = session.Id, offset = session.Offset });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ErrorResult(exception);
        }
    }

    [HttpPatch("uploads/{id}")]
    [RequestSizeLimit(long.MaxValue)]
    public async Task<IActionResult> AppendUpload(string id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (!long.TryParse(
                Request.Headers["Upload-Offset"].ToString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var offset) || offset < 0)
        {
            return TextError(StatusCodes.Status400BadRequest, "Upload-Offset fehlt oder ist ungültig.");
        }

        try
        {
            var progress = await _files.AppendUploadAsync(id, offset, Request.Body, cancellationToken, user.Id);
            return Json(new { id, offset = progress.Offset, path = progress.Path });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ErrorResult(exception);
        }
    }

    [HttpDelete("uploads/{id}")]
    public async Task<IActionResult> CancelUpload(string id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        try
        {
            await _files.CancelUploadAsync(id, cancellationToken, user.Id);
            return NoContent();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ErrorResult(exception);
        }
    }

    private async Task<FilesViewModel> BuildModelAsync(
        string directory,
        HomeCloudUserContext user,
        CancellationToken cancellationToken)
    {
        var model = new FilesViewModel
        {
            Directory = directory,
            UserName = user.Name,
            Writable = IsWritable,
            AntiForgeryToken = _antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? "",
            Breadcrumbs = BuildBreadcrumbs(directory),
        };
        try
        {
            var entries = await _files.ListAsync(directory, cancellationToken);
            model.Entries = entries.Select(ToEntry).ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            model.Problem = Describe(exception).Message;
            model.Writable = false;
        }

        try
        {
            var space = await _files.GetSpaceAsync(cancellationToken);
            if (space is not null)
            {
                model.SpaceText = $"{FormatSize(space.Used)} von {FormatSize(space.Total)} belegt · {FormatSize(space.Free)} frei";
                model.SpacePercent = (int)Math.Round(space.Percent, MidpointRounding.AwayFromZero);
            }
            else
            {
                model.SpaceText = "Speicherplatz nicht verfügbar";
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            model.SpaceText = Describe(exception).Message;
        }

        return model;
    }

    private async Task<FilesTrashViewModel> BuildTrashModelAsync(
        HomeCloudUserContext user,
        CancellationToken cancellationToken)
    {
        var model = new FilesTrashViewModel
        {
            UserName = user.Name,
            Writable = IsWritable,
            AntiForgeryToken = _antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? "",
        };
        try
        {
            var entries = await _files.ListTrashAsync(cancellationToken);
            model.Entries = entries.Select(ToTrashEntry).ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            model.Problem = Describe(exception).Message;
            model.Writable = false;
        }

        return model;
    }

    private async Task<IActionResult> TrashListResultAsync(
        HomeCloudUserContext user,
        string? notice,
        string? error,
        CancellationToken cancellationToken)
    {
        var model = await BuildTrashModelAsync(user, cancellationToken);
        model.Notice = notice;
        model.Error = error;
        return PartialView("TrashList", model);
    }

    private async Task<IActionResult> ListResultAsync(
        string directory,
        HomeCloudUserContext user,
        string? notice,
        string? error,
        CancellationToken cancellationToken)
    {
        var model = await BuildModelAsync(directory, user, cancellationToken);
        model.Notice = notice;
        model.Error = error;
        return PartialView("List", model);
    }

    private FilesEntryViewModel ToEntry(HomeCloudFileEntry entry) => new()
    {
        Name = entry.Name,
        Path = entry.Path,
        IsDirectory = entry.IsDirectory,
        Size = entry.Size,
        LastModifiedUtc = entry.LastModifiedUtc,
        SizeText = entry.IsDirectory ? "" : FormatSize(entry.Size),
        Date = entry.LastModifiedUtc.ToLocalTime().ToString("dd.MM.yyyy", GermanCulture),
        Preview = !entry.IsDirectory && InlineTypes.ContainsKey(Path.GetExtension(entry.Name)),
        Protected = IsProtected(entry.Path),
    };

    private FilesTrashEntryViewModel ToTrashEntry(HomeCloudTrashEntry entry) => new()
    {
        Id = entry.Id,
        Name = entry.Name,
        OriginalPath = entry.OriginalPath,
        IsDirectory = entry.IsDirectory,
        Size = entry.Size,
        SizeText = entry.IsDirectory ? "" : FormatSize(entry.Size),
        Date = entry.DeletedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", GermanCulture),
        Protected = IsProtected(entry.OriginalPath),
    };

    private bool IsWritable => _options.Writable || _files is FileService service && service.Writable;

    private bool IsProtected(string path)
    {
        var normalizedPath = path.Trim('/');
        foreach (var protectedPath in _options.Protected ?? [])
        {
            var folder = protectedPath.Trim('/');
            if (folder.Length == 0)
            {
                continue;
            }

            if (string.Equals(normalizedPath, folder, StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith(normalizedPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<FilesBreadcrumb> BuildBreadcrumbs(string directory)
    {
        var result = new List<FilesBreadcrumb> { new("Alle Dateien", "") };
        var current = "";
        foreach (var part in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? part : current + "/" + part;
            result.Add(new FilesBreadcrumb(part, current));
        }

        return result;
    }

    internal static string FormatSize(long size)
    {
        double value = size;
        var unit = 0;
        while (value >= 999.5 && unit < SizeUnits.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        var digits = unit > 0 && value < 9.95 ? 1 : 0;
        return value.ToString("F" + digits, GermanCulture) + " " + SizeUnits[unit];
    }

    private static bool IsConfirmed(string? value) =>
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
        bool.TryParse(value, out var confirmed) && confirmed;

    private static string LeafName(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? path : path[(separator + 1)..];
    }

    private static DateTimeOffset? ParseModified(JsonElement? value)
    {
        if (value is null)
        {
            return null;
        }

        var element = value.Value;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var milliseconds))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }

        if (element.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(
                element.GetString() ?? "",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException("modified muss Unix-Milliseconds oder ein ISO-Datum sein.");
    }

    private static string ContentDisposition(string kind, string name)
    {
        var encoded = new StringBuilder();
        foreach (var value in Encoding.UTF8.GetBytes(name))
        {
            var character = (char)value;
            var unreserved = character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
                             || character is '-' or '.' or '_' or '~';
            if (unreserved)
            {
                encoded.Append(character);
            }
            else
            {
                encoded.Append('%').Append(value.ToString("X2"));
            }
        }

        return $"{kind}; filename*=UTF-8''{encoded}";
    }

    private static (int Status, string Message) Describe(Exception exception)
    {
        if (exception is HomeCloudUploadBusyException)
        {
            return (StatusCodes.Status409Conflict, "Upload läuft bereits. Neuer Versuch mit dem gemeldeten Offset.");
        }

        if (exception is HomeCloudNoSpaceException)
        {
            return (StatusCodes.Status507InsufficientStorage, "Auf dem Dateisystem ist nicht genug freier Speicherplatz.");
        }

        if (exception is HomeCloudUploadTooLargeException)
        {
            return (StatusCodes.Status413RequestEntityTooLarge, "Die Datei überschreitet das Upload-Limit.");
        }

        if (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return (StatusCodes.Status404NotFound, "Das gibt es nicht mehr.");
        }

        if (exception is UnauthorizedAccessException)
        {
            return (StatusCodes.Status403Forbidden,
                "Der Bereich ist schreibgeschützt oder die Änderung ist geschützt.");
        }

        if (exception is ArgumentException)
        {
            return (StatusCodes.Status400BadRequest, "Pfad oder Name ist ungültig.");
        }

        if (exception is InvalidDataException or JsonException)
        {
            return (StatusCodes.Status409Conflict, "Der Upload oder die Änderung ist nicht zulässig.");
        }

        if (exception is IOException)
        {
            return (StatusCodes.Status409Conflict,
                "Der Name existiert bereits oder das Dateisystem hat den Zugriff verweigert.");
        }

        if (exception is InvalidOperationException)
        {
            return (StatusCodes.Status503ServiceUnavailable, "Der HomeCloud-Ordner ist nicht verfügbar.");
        }

        return (StatusCodes.Status500InternalServerError, "Interner Fehler.");
    }

    private static ContentResult TextError(int status, string message) => new()
    {
        Content = message,
        ContentType = "text/plain; charset=utf-8",
        StatusCode = status,
    };

    private static ContentResult ErrorResult(Exception exception)
    {
        var error = Describe(exception);
        return TextError(error.Status, error.Message);
    }
}

// Die Modelle liegen bewusst in dieser neuen Controllerdatei; bestehende Models
// werden nicht verändert.
public sealed class FilesViewModel
{
    public string UserName { get; set; } = "";
    public string Directory { get; set; } = "";
    public IReadOnlyList<FilesBreadcrumb> Breadcrumbs { get; set; } = [];
    public IReadOnlyList<FilesEntryViewModel> Entries { get; set; } = [];
    public bool Writable { get; set; }
    public string AntiForgeryToken { get; set; } = "";
    public string? Notice { get; set; }
    public string? Error { get; set; }
    public string? Problem { get; set; }
    public string? SpaceText { get; set; }
    public int? SpacePercent { get; set; }
}

public sealed class FilesTrashViewModel
{
    public string UserName { get; set; } = "";
    public IReadOnlyList<FilesTrashEntryViewModel> Entries { get; set; } = [];
    public bool Writable { get; set; }
    public string AntiForgeryToken { get; set; } = "";
    public string? Notice { get; set; }
    public string? Error { get; set; }
    public string? Problem { get; set; }
}

public sealed class FilesTrashEntryViewModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public string SizeText { get; set; } = "";
    public string Date { get; set; } = "";
    public bool Protected { get; set; }
}

public sealed class FilesEntryViewModel
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public DateTimeOffset LastModifiedUtc { get; set; }
    public string SizeText { get; set; } = "";
    public string Date { get; set; } = "";
    public bool Preview { get; set; }
    public bool Protected { get; set; }
}

public sealed record FilesBreadcrumb(string Name, string Path);

public sealed class FilesDirectoryRequest
{
    public string Dir { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class FilesRenameRequest
{
    public string Dir { get; set; } = "";
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Confirmed { get; set; }
}

public sealed class FilesDeleteRequest
{
    public string Dir { get; set; } = "";
    public string[] Path { get; set; } = [];
    public string? Confirmed { get; set; }
}

public sealed class FilesMoveRequest
{
    public string Dir { get; set; } = "";
    public string? Dest { get; set; }
    public string[] Path { get; set; } = [];
    public string? Confirmed { get; set; }
}

public sealed class FilesTrashRequest
{
    public string Id { get; set; } = "";
    public string? Confirmed { get; set; }
}

public sealed class FilesEmptyTrashRequest
{
    public string[] Ids { get; set; } = [];
    public string? Confirmed { get; set; }
}

public sealed class FilesAskRequest
{
    public string Dir { get; set; } = "";
    public string Action { get; set; } = "";
    public string[] Path { get; set; } = [];
    public string? Name { get; set; }
    public string[] Dest { get; set; } = [];
    public string? Confirmed { get; set; }
}

public sealed class FilesAskViewModel
{
    public string Action { get; set; } = "";
    public string Dir { get; set; } = "";
    public IReadOnlyList<string> Paths { get; set; } = [];
    public IReadOnlyList<string> Names { get; set; } = [];
    public string Name { get; set; } = "";
    public bool Protected { get; set; }
    public string? Error { get; set; }
    public string Dest { get; set; } = "";
    public IReadOnlyList<FilesBreadcrumb> Crumbs { get; set; } = [];
    public IReadOnlyList<FilesEntryViewModel> Folders { get; set; } = [];
    public bool Here { get; set; }
    public string AntiForgeryToken { get; set; } = "";
}

public sealed class FilesUploadRequest
{
    public string Dir { get; set; } = "";
    public string Name { get; set; } = "";
    public IFormFile? File { get; set; }
}

public sealed class FilesUploadStartRequest
{
    public string Dir { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public JsonElement? Modified { get; set; }
}
