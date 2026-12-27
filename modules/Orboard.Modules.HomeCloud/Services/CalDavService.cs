using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OrchardCore.Users.Services;
using YesSql;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Der nach Basic Auth ermittelte HomeCloud-Benutzer.</summary>
public sealed record CalDavUser(string Id, string Name);

/// <summary>Ein validiertes iCalendar-Dokument mit den für den Store benötigten Metadaten.</summary>
public sealed record CalDavCalendar(
    string Uid,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt,
    string ICal);

public enum CalDavMutationStatus
{
    Created,
    Updated,
    Deleted,
    NotFound,
    PreconditionFailed,
    PreconditionRequired,
    InvalidPrecondition,
    UidConflict,
}

public sealed record CalDavMutationResult(CalDavMutationStatus Status, CalendarEvent? Event);

public enum CalDavReadPrecondition
{
    None,
    NotModified,
    Failed,
    Invalid,
}

public sealed class CalDavValidationException : Exception
{
    public CalDavValidationException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public CalDavValidationException(string message) : base(message)
    {
    }
}

/// <summary>
/// CalDAV-Fachlogik ohne Browser-Authentifizierung. Der Controller erzeugt diese Klasse
/// bewusst selbst, damit das Modul ohne eine zusätzliche Startup-Registrierung auskommt.
/// </summary>
public sealed class CalDavService
{
    public const int MaxICalendarBytes = 1024 * 1024;

    // Der Store besitzt kein atomares Compare-and-Swap. Dieses Lock verhindert innerhalb
    // dieses Prozesses zwei DAV-Schreibzugriffe auf denselben Benutzer; die ETag-Prüfung
    // erfolgt dabei unmittelbar vor dem Speichern. Eine atomare Sperre über Prozessgrenzen
    // oder gleichzeitige HomeController-Schreibzugriffe ist mit dieser Store-API nicht möglich.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> WriteLocks =
        new(StringComparer.Ordinal);

    private readonly HomeCloudStore _store;
    private readonly IUserService _users;
    private readonly OrchardAccountService _accounts;

    public CalDavService(HomeCloudStore store, IUserService users, OrchardAccountService accounts)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
    }

    /// <summary>Prüft Basic Auth gegen einen OrchardCore-Benutzer und dessen App-Passwort-Hash.</summary>
    public async Task<CalDavUser?> AuthenticateAsync(string? authorization, CancellationToken cancellationToken = default)
    {
        if (!TryBasicCredentials(authorization, out var userName, out var password) ||
            userName is null || password is null)
        {
            return null;
        }

        var user = await _users.GetUserAsync(userName);
        if (user is null || !string.Equals(user.UserName, userName, StringComparison.OrdinalIgnoreCase) ||
            !await _accounts.IsAllowedAsync(user))
        {
            return null;
        }

        var principal = await _users.CreatePrincipalAsync(user);
        if (principal is null)
        {
            return null;
        }

        HomeCloudUserContext context;
        try
        {
            context = HomeCloudUser.Current(principal);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var hash = HashToken(password);
        var access = (await _store.ListAsync<AppPassword>(context.Id, HomeCloudKinds.AppPassword, cancellationToken))
            .FirstOrDefault(candidate => HashEquals(candidate.Hash, hash));
        if (access is null)
        {
            return null;
        }

        access.LastUsedAt = DateTimeOffset.UtcNow;
        await _store.SaveAsync(
            access, context.Id, context.Name, HomeCloudKinds.AppPassword, access.Hash, cancellationToken);
        return new CalDavUser(context.Id, context.Name);
    }

    public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(
        string userId, CancellationToken cancellationToken = default) =>
        _store.ListAsync<CalendarEvent>(userId, HomeCloudKinds.Event, cancellationToken);

    public async Task<CalendarEvent?> GetEventAsync(
        string userId, string fileName, CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeFileName(fileName, out var normalized))
        {
            throw new CalDavValidationException("Ungültiger Termin-Dateiname.");
        }

        var events = await ListEventsAsync(userId, cancellationToken);
        return events.FirstOrDefault(item => string.Equals(item.Name, normalized, StringComparison.Ordinal));
    }

    public async Task<string> ExportAsync(string userId, CancellationToken cancellationToken = default) =>
        Export(await ListEventsAsync(userId, cancellationToken));

    /// <summary>
    /// Speichert einen Termin unter einer ETag-Bedingung. Bestehende Ressourcen erfordern
    /// If-Match; dadurch wird ein unbedingtes Überschreiben durch DAV verhindert.
    /// </summary>
    public async Task<CalDavMutationResult> PutEventAsync(
        string userId,
        string userName,
        string fileName,
        CalDavCalendar calendar,
        string? ifMatch,
        string? ifNoneMatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        if (!TryNormalizeFileName(fileName, out var normalized))
        {
            throw new CalDavValidationException("Ungültiger Termin-Dateiname.");
        }

        var gate = WriteLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var events = await ListEventsAsync(userId, cancellationToken);
            var existing = events.FirstOrDefault(item =>
                string.Equals(item.Name, normalized, StringComparison.Ordinal));
            var precondition = CheckWritePrecondition(
                existing is not null, existing?.Etag, ifMatch, ifNoneMatch);
            if (precondition is not null)
            {
                return new CalDavMutationResult(precondition.Value, null);
            }

            if (events.Any(item =>
                    (existing is null || item.Id != existing.Id) &&
                    string.Equals(item.Uid, calendar.Uid, StringComparison.Ordinal)))
            {
                return new CalDavMutationResult(CalDavMutationStatus.UidConflict, null);
            }

            var entity = existing ?? new CalendarEvent();
            entity.Name = normalized;
            entity.Uid = calendar.Uid;
            entity.Etag = Guid.NewGuid().ToString("N");
            entity.StartsAt = calendar.StartsAt ?? DateTimeOffset.MinValue;
            entity.EndsAt = calendar.EndsAt;
            entity.ICal = calendar.ICal;
            CalendarDocumentService.ApplyDetails(entity, entity.ICal);
            entity.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await _store.SaveAsync(
                    entity, userId, userName, HomeCloudKinds.Event, cancellationToken: cancellationToken);
                await _store.CommitAsync(cancellationToken);
                return new CalDavMutationResult(
                    existing is null ? CalDavMutationStatus.Created : CalDavMutationStatus.Updated, entity);
            }
            catch (ConcurrencyException)
            {
                await _store.ResetAsync();
                return new CalDavMutationResult(CalDavMutationStatus.PreconditionFailed, null);
            }
            catch (Exception exception) when (HomeCloudStore.IsUniqueViolation(exception))
            {
                await _store.ResetAsync();
                return new CalDavMutationResult(CalDavMutationStatus.UidConflict, null);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<CalDavMutationResult> DeleteEventAsync(
        string userId,
        string fileName,
        string? ifMatch,
        string? ifNoneMatch,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeFileName(fileName, out var normalized))
        {
            throw new CalDavValidationException("Ungültiger Termin-Dateiname.");
        }

        var gate = WriteLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var events = await ListEventsAsync(userId, cancellationToken);
            var existing = events.FirstOrDefault(item =>
                string.Equals(item.Name, normalized, StringComparison.Ordinal));
            if (existing is null)
            {
                return new CalDavMutationResult(CalDavMutationStatus.NotFound, null);
            }

            var precondition = CheckWritePrecondition(true, existing.Etag, ifMatch, ifNoneMatch);
            if (precondition is not null)
            {
                return new CalDavMutationResult(precondition.Value, null);
            }

            try
            {
                await _store.DeleteAsync(existing.Id, userId, HomeCloudKinds.Event, cancellationToken);
                await _store.CommitAsync(cancellationToken);
                return new CalDavMutationResult(CalDavMutationStatus.Deleted, existing);
            }
            catch (ConcurrencyException)
            {
                await _store.ResetAsync();
                return new CalDavMutationResult(CalDavMutationStatus.PreconditionFailed, null);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Gilt für GET/HEAD und erzeugt 304 beziehungsweise 412-Antworten.</summary>
    public static CalDavReadPrecondition CheckReadPreconditions(
        string? etag, string? ifMatch, string? ifNoneMatch)
    {
        List<EntityTag>? match = null;
        List<EntityTag>? none = null;
        if (ifMatch is not null)
        {
            match = ParseEntityTags(ifMatch);
            if (match is null) return CalDavReadPrecondition.Invalid;
        }
        if (ifNoneMatch is not null)
        {
            none = ParseEntityTags(ifNoneMatch);
            if (none is null) return CalDavReadPrecondition.Invalid;
        }

        var exists = !string.IsNullOrEmpty(etag);
        if (match is not null && !Matches(match, etag, exists, strong: true))
        {
            return CalDavReadPrecondition.Failed;
        }
        if (none is not null && Matches(none, etag, exists, strong: false))
        {
            return CalDavReadPrecondition.NotModified;
        }
        return CalDavReadPrecondition.None;
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string QuoteEtag(string? etag)
    {
        if (string.IsNullOrEmpty(etag)) return "\"\"";
        return etag.Length >= 2 && etag[0] == '\"' && etag[^1] == '\"' ? etag : $"\"{etag}\"";
    }

    public static bool TryNormalizeFileName(string? value, out string fileName)
    {
        fileName = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        var candidate = value;
        if (candidate.Contains('/') || candidate.Contains('\\') || candidate.Any(char.IsControl) ||
            candidate is "." or "..")
        {
            return false;
        }
        if (!candidate.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
        {
            candidate += ".ics";
        }
        if (Encoding.UTF8.GetByteCount(candidate) > 255) return false;
        fileName = candidate;
        return true;
    }

    private static CalDavMutationStatus? CheckWritePrecondition(
        bool exists, string? etag, string? ifMatch, string? ifNoneMatch)
    {
        List<EntityTag>? match = null;
        List<EntityTag>? none = null;
        if (ifMatch is not null)
        {
            match = ParseEntityTags(ifMatch);
            if (match is null) return CalDavMutationStatus.InvalidPrecondition;
        }
        if (ifNoneMatch is not null)
        {
            none = ParseEntityTags(ifNoneMatch);
            if (none is null) return CalDavMutationStatus.InvalidPrecondition;
        }

        if (match is not null && !Matches(match, etag, exists, strong: true))
        {
            return CalDavMutationStatus.PreconditionFailed;
        }
        if (none is not null && Matches(none, etag, exists, strong: false))
        {
            return CalDavMutationStatus.PreconditionFailed;
        }
        if (exists && match is null)
        {
            return CalDavMutationStatus.PreconditionRequired;
        }
        return null;
    }

    private static bool TryBasicCredentials(
        string? authorization, out string? userName, out string? password)
    {
        userName = null;
        password = null;
        if (string.IsNullOrWhiteSpace(authorization) ||
            !authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(authorization[6..].Trim());
            var credentials = new UTF8Encoding(false, true).GetString(bytes);
            var colon = credentials.IndexOf(':');
            if (colon <= 0) return false;
            userName = credentials[..colon];
            password = credentials[(colon + 1)..];
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool HashEquals(string? left, string right)
    {
        if (string.IsNullOrEmpty(left)) return false;
        var leftBytes = Encoding.ASCII.GetBytes(left.ToUpperInvariant());
        var rightBytes = Encoding.ASCII.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private sealed record EntityTag(bool Star, bool Weak, string Value);

    private static bool Matches(
        IReadOnlyList<EntityTag> tags, string? etag, bool exists, bool strong)
    {
        if (tags.Any(tag => tag.Star)) return exists;
        if (!exists || etag is null) return false;
        var current = QuoteEtag(etag);
        return tags.Any(tag => tag.Value == current && (strong ? !tag.Weak : true));
    }

    private static List<EntityTag>? ParseEntityTags(string header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var tags = new List<EntityTag>();
        var position = 0;
        while (position < header.Length)
        {
            while (position < header.Length && char.IsWhiteSpace(header[position])) position++;
            if (position >= header.Length) return null;
            if (header[position] == '*')
            {
                tags.Add(new EntityTag(true, false, "*"));
                position++;
            }
            else
            {
                var weak = false;
                if (position + 1 < header.Length && header[position] == 'W' && header[position + 1] == '/')
                {
                    weak = true;
                    position += 2;
                }
                if (position >= header.Length || header[position] != '\"') return null;
                var start = position++;
                while (position < header.Length && header[position] != '\"')
                {
                    if (header[position] is '\r' or '\n') return null;
                    position++;
                }
                if (position >= header.Length) return null;
                position++;
                tags.Add(new EntityTag(false, weak, header[start..position]));
            }

            while (position < header.Length && char.IsWhiteSpace(header[position])) position++;
            if (position < header.Length)
            {
                if (header[position] != ',') return null;
                position++;
                if (position >= header.Length) return null;
            }
        }
        if (tags.Count > 1 && tags.Any(tag => tag.Star)) return null;
        return tags;
    }

    /// <summary>Parst und validiert ein VCALENDAR mit VEVENT-Inhalten.</summary>
    public static CalDavCalendar ParseICalendar(string source)
    {
        if (source is null) throw new CalDavValidationException("Der iCalendar-Inhalt fehlt.");
        var document = ParseDocument(source);
        var events = document.Root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
        if (events.Count == 0 || document.Root.Children.Any(component =>
                component.Name.Equals("VTODO", StringComparison.OrdinalIgnoreCase) ||
                component.Name.Equals("VJOURNAL", StringComparison.OrdinalIgnoreCase)))
        {
            throw new CalDavValidationException("Das Dokument muss ausschließlich VEVENT-Termine enthalten.");
        }

        var uid = RequiredSingle(events[0], "UID").TextValue();
        if (uid.Length == 0 || uid.Any(char.IsControl))
        {
            throw new CalDavValidationException("UID ist leer oder enthält Steuerzeichen.");
        }
        foreach (var calendarEvent in events)
        {
            var eventUid = RequiredSingle(calendarEvent, "UID").TextValue();
            if (!string.Equals(eventUid, uid, StringComparison.Ordinal))
            {
                throw new CalDavValidationException("Ein Termin-Ressource darf nur eine UID enthalten.");
            }
        }

        var first = events[0];
        var startProperty = RequiredSingle(first, "DTSTART");
        var masterCount = events.Count(calendarEvent => OptionalSingle(calendarEvent, "RECURRENCE-ID") is null);
        if (masterCount > 1)
        {
            throw new CalDavValidationException("Eine Termin-Ressource darf nur einen Master-VEVENT enthalten.");
        }
        var details = CalendarDocumentService.ReadDetails(WriteDocument(document));
        var start = details.Start.ToDateTimeOffset(TimeZoneInfo.Local);
        var end = details.End.ToDateTimeOffset(TimeZoneInfo.Local);
        return new CalDavCalendar(uid, start, end, WriteDocument(document));
    }

    internal static Document ParseDocument(string source)
    {
        if (Encoding.UTF8.GetByteCount(source) > MaxICalendarBytes)
        {
            throw new CalDavValidationException("Der iCalendar-Inhalt ist größer als 1 MiB.");
        }

        var normalized = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.Length > 0 && normalized[0] == '\uFEFF') normalized = normalized[1..];
        normalized = normalized.TrimEnd('\n');
        if (normalized.Length == 0) throw new CalDavValidationException("Der iCalendar-Inhalt ist leer.");

        var logicalLines = new List<string>();
        foreach (var line in normalized.Split('\n'))
        {
            if (line.Length == 0) throw new CalDavValidationException("Leere iCalendar-Zeilen sind nicht zulässig.");
            if (line[0] is ' ' or '\t')
            {
                if (logicalLines.Count == 0)
                {
                    throw new CalDavValidationException("Die erste iCalendar-Zeile ist eine Fortsetzung.");
                }
                logicalLines[^1] += line[1..];
            }
            else
            {
                logicalLines.Add(line);
            }
        }

        Component? root = null;
        var stack = new Stack<Component>();
        foreach (var logicalLine in logicalLines)
        {
            var line = ParseContentLine(logicalLine);
            if (line.Name.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
            {
                var componentName = line.Value.Trim();
                if (!IsToken(componentName)) throw new CalDavValidationException("Ungültiger Komponentenname.");
                var component = new Component(componentName);
                if (stack.Count == 0)
                {
                    if (root is not null) throw new CalDavValidationException("Mehrere Wurzelkomponenten gefunden.");
                    root = component;
                }
                else
                {
                    stack.Peek().Children.Add(component);
                }
                stack.Push(component);
            }
            else if (line.Name.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0 ||
                    !stack.Peek().Name.Equals(line.Value.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new CalDavValidationException("END passt nicht zu BEGIN.");
                }
                stack.Pop();
            }
            else
            {
                if (stack.Count == 0) throw new CalDavValidationException("Eigenschaft außerhalb einer Komponente.");
                stack.Peek().Properties.Add(line);
            }
        }

        if (root is null || stack.Count != 0)
        {
            throw new CalDavValidationException("VCALENDAR ist nicht vollständig geschlossen.");
        }
        ValidateDocument(root);
        return new Document(root);
    }

    private static void ValidateDocument(Component root)
    {
        if (!root.Name.Equals("VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            throw new CalDavValidationException("Die Wurzelkomponente muss VCALENDAR sein.");
        }
        var version = RequiredSingle(root, "VERSION");
        if (!string.Equals(version.Value.Trim(), "2.0", StringComparison.Ordinal))
        {
            throw new CalDavValidationException("Nur iCalendar VERSION 2.0 wird unterstützt.");
        }
        if (RequiredSingle(root, "PRODID").Value.Length == 0)
        {
            throw new CalDavValidationException("PRODID darf nicht leer sein.");
        }

        foreach (var calendarEvent in root.Children.Where(component =>
                     component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)))
        {
            ValidateEvent(calendarEvent);
        }
    }

    private static void ValidateEvent(Component calendarEvent)
    {
        var uid = RequiredSingle(calendarEvent, "UID").TextValue();
        if (uid.Length == 0 || uid.Any(char.IsControl))
        {
            throw new CalDavValidationException("Jeder VEVENT benötigt eine gültige UID.");
        }
        ParseDateTime(RequiredSingle(calendarEvent, "DTSTAMP"));
        var startProperty = RequiredSingle(calendarEvent, "DTSTART");
        var endProperty = OptionalSingle(calendarEvent, "DTEND");
        var durationProperty = OptionalSingle(calendarEvent, "DURATION");
        if (endProperty is not null && durationProperty is not null)
        {
            throw new CalDavValidationException("DTEND und DURATION dürfen nicht gemeinsam auftreten.");
        }

        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        if (startProperty is not null) start = ParseDateTime(startProperty);
        if (endProperty is not null) end = ParseDateTime(endProperty);
        if (durationProperty is not null)
        {
            var duration = ParseDuration(durationProperty.Value);
            if (duration <= TimeSpan.Zero) throw new CalDavValidationException("DURATION muss positiv sein.");
            if (start is not null) end = AddDuration(start.Value, durationProperty);
        }
        if (start is not null && end is not null && end <= start)
        {
            throw new CalDavValidationException("DTEND muss nach DTSTART liegen.");
        }
    }

    private static ContentLine ParseContentLine(string logicalLine)
    {
        if (logicalLine.Any(character => char.IsControl(character) && character != '\t'))
        {
            throw new CalDavValidationException("Steuerzeichen in iCalendar-Zeilen sind nicht zulässig.");
        }
        var colon = FindOutsideQuotes(logicalLine, ':');
        if (colon <= 0) throw new CalDavValidationException("iCalendar-Zeile ohne Doppelpunkt.");
        var left = logicalLine[..colon];
        var parts = SplitOutsideQuotes(left, ';');
        var name = parts[0];
        if (!IsToken(name)) throw new CalDavValidationException("Ungültiger Eigenschaftsname.");
        var parameters = new List<Parameter>();
        for (var index = 1; index < parts.Count; index++)
        {
            var part = parts[index];
            var equals = FindOutsideQuotes(part, '=');
            if (equals <= 0) throw new CalDavValidationException("Ungültiger iCalendar-Parameter.");
            var parameterName = part[..equals];
            if (!IsToken(parameterName)) throw new CalDavValidationException("Ungültiger Parametername.");
            var parameterValue = part[(equals + 1)..].Trim();
            if (parameterValue.StartsWith('\"') || parameterValue.EndsWith('\"'))
            {
                if (parameterValue.Length < 2 || parameterValue[0] != '\"' || parameterValue[^1] != '\"')
                {
                    throw new CalDavValidationException("Nicht geschlossener Parameterwert.");
                }
                parameterValue = parameterValue[1..^1];
            }
            parameters.Add(new Parameter(parameterName, parameterValue));
        }
        return new ContentLine(logicalLine, name, logicalLine[(colon + 1)..], parameters, logicalLine[..(colon + 1)]);
    }

    private static int FindOutsideQuotes(string value, char sought)
    {
        var quoted = false;
        var escaped = false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (quoted && character == '\\')
            {
                escaped = true;
                continue;
            }
            if (character == '\"')
            {
                quoted = !quoted;
                continue;
            }
            if (character == sought && !quoted) return index;
        }
        if (quoted) throw new CalDavValidationException("Nicht geschlossener Anführungsstrich.");
        return -1;
    }

    private static List<string> SplitOutsideQuotes(string value, char separator)
    {
        var parts = new List<string>();
        var quoted = false;
        var escaped = false;
        var start = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (quoted && character == '\\')
            {
                escaped = true;
                continue;
            }
            if (character == '\"')
            {
                quoted = !quoted;
                continue;
            }
            if (character == separator && !quoted)
            {
                parts.Add(value[start..index]);
                start = index + 1;
            }
        }
        if (quoted) throw new CalDavValidationException("Nicht geschlossener Anführungsstrich.");
        parts.Add(value[start..]);
        return parts;
    }

    private static bool IsToken(string value) =>
        value.Length > 0 && value.All(character => char.IsLetterOrDigit(character) || character == '-');

    private static ContentLine RequiredSingle(Component component, string name)
    {
        var property = OptionalSingle(component, name);
        return property ?? throw new CalDavValidationException($"{name} fehlt in {component.Name}.");
    }

    private static ContentLine? OptionalSingle(Component component, string name)
    {
        var properties = component.Properties.Where(property =>
            property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (properties.Count > 1) throw new CalDavValidationException($"{name} darf nur einmal vorkommen.");
        return properties.FirstOrDefault();
    }

    private static DateTimeOffset ParseDateTime(ContentLine property)
    {
        var value = property.Value.Trim();
        var parameterValue = property.Parameter("VALUE");
        var dateOnly = string.Equals(parameterValue, "DATE", StringComparison.OrdinalIgnoreCase) ||
                       value.Length == 8 && value.All(char.IsDigit);
        if (dateOnly)
        {
            if (DateTimeOffset.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var date))
            {
                return date;
            }
            throw new CalDavValidationException($"Ungültiges Datum in {property.Name}.");
        }

        if (value.EndsWith("Z", StringComparison.Ordinal))
        {
            if (DateTimeOffset.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
            {
                return utc;
            }
            throw new CalDavValidationException($"Ungültiger UTC-Zeitpunkt in {property.Name}.");
        }

        var timeZoneId = property.Parameter("TZID");
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var timeZone))
            {
                throw new CalDavValidationException($"TZID {timeZoneId} ist auf diesem System nicht verfügbar.");
            }
            if (DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var local))
            {
                return new DateTimeOffset(local, timeZone.GetUtcOffset(local));
            }
            throw new CalDavValidationException($"Ungültiger Zeitpunkt in {property.Name}.");
        }

        if (DateTimeOffset.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var floating))
        {
            return floating;
        }
        throw new CalDavValidationException($"Ungültiger Zeitpunkt in {property.Name}.");
    }

    private static DateTimeOffset AddDuration(DateTimeOffset start, ContentLine duration)
    {
        try
        {
            return start + ParseDuration(duration.Value);
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException)
        {
            throw new CalDavValidationException("DURATION überschreitet den unterstützten Datumsbereich.");
        }
    }

    internal static TimeSpan ParseDuration(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value[0] != 'P') return TimeSpan.Zero;
        var match = System.Text.RegularExpressions.Regex.Match(
            value,
            @"^P(?:(?<weeks>[0-9]+)W|(?:(?<days>[0-9]+)D)?(?:T(?:(?<hours>[0-9]+)H)?(?:(?<minutes>[0-9]+)M)?(?:(?<seconds>[0-9]+)S)?)?)$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success || (match.Groups["weeks"].Length == 0 && match.Groups["days"].Length == 0 &&
                               match.Groups["hours"].Length == 0 && match.Groups["minutes"].Length == 0 &&
                               match.Groups["seconds"].Length == 0))
        {
            return TimeSpan.Zero;
        }
        try
        {
            var days = checked((match.Groups["weeks"].Success
                ? long.Parse(match.Groups["weeks"].Value, CultureInfo.InvariantCulture) * 7
                : 0) + (match.Groups["days"].Success
                ? long.Parse(match.Groups["days"].Value, CultureInfo.InvariantCulture)
                : 0));
            var hours = match.Groups["hours"].Success
                ? long.Parse(match.Groups["hours"].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = match.Groups["minutes"].Success
                ? long.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture) : 0;
            var seconds = match.Groups["seconds"].Success
                ? long.Parse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture) : 0;
            return TimeSpan.FromDays(days) + TimeSpan.FromHours(hours) +
                   TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
        }
        catch (Exception exception) when (exception is OverflowException or FormatException)
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>Erzeugt einen gültigen VCALENDAR-Export aus den gespeicherten Terminen.</summary>
    public static string Export(IEnumerable<CalendarEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var root = new Component("VCALENDAR");
        root.Properties.Add(NewLine("VERSION:2.0", "VERSION", "2.0"));
        root.Properties.Add(NewLine("PRODID:-//Orboard//HomeCloud//DE", "PRODID", "-//Orboard//HomeCloud//DE"));
        var timeZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var calendarEvent in events)
        {
            if (string.IsNullOrEmpty(calendarEvent.ICal))
            {
                root.Children.Add(FallbackEvent(calendarEvent));
                continue;
            }
            Document? document = null;
            try
            {
                document = ParseDocument(calendarEvent.ICal);
            }
            catch (CalDavValidationException)
            {
                // Alte oder beschädigte Dashboard-Einträge werden als minimale, gültige
                // VEVENT-Darstellung exportiert, statt den gesamten Export zu verhindern.
            }

            var eventComponents = document?.Root.Children.Where(component =>
                component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
            if (document is not null && eventComponents is { Count: > 0 })
            {
                foreach (var timeZone in document.Root.Children.Where(component =>
                             component.Name.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase)))
                {
                    var id = OptionalSingle(timeZone, "TZID")?.Value ?? Guid.NewGuid().ToString("N");
                    if (timeZones.Add(id)) root.Children.Add(Clone(timeZone));
                }
                foreach (var eventComponent in eventComponents) root.Children.Add(Clone(eventComponent));
            }
            else
            {
                root.Children.Add(FallbackEvent(calendarEvent));
            }
        }
        return WriteDocument(new Document(root));
    }

    private static Component FallbackEvent(CalendarEvent calendarEvent)
    {
        var component = new Component("VEVENT");
        var fallbackKey = $"{calendarEvent.Name}:{calendarEvent.UpdatedAt:O}";
        var uid = string.IsNullOrWhiteSpace(calendarEvent.Uid)
            ? $"homecloud-{calendarEvent.Id}-{HashToken(fallbackKey)}"
            : calendarEvent.Uid;
        component.Properties.Add(NewLine($"UID:{EscapeText(uid)}", "UID", uid));
        var stamp = calendarEvent.UpdatedAt.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        component.Properties.Add(NewLine($"DTSTAMP:{stamp}", "DTSTAMP", stamp));

        // Auch ein leerer Alt-Datensatz muss einen exportierbaren, valide
        // spezifizierten VEVENT liefern. Andernfalls würde ParseICalendar den
        // eigenen Export mit "DTSTART fehlt" ablehnen.
        var start = calendarEvent.StartsAt == DateTimeOffset.MinValue
            ? DateTimeOffset.UnixEpoch
            : calendarEvent.StartsAt;
        var end = calendarEvent.EndsAt is { } candidate && candidate > start
            ? candidate
            : start.AddHours(1);
        if (calendarEvent.AllDay)
        {
            var startDate = start.Date;
            var endDate = end.Date > startDate ? end.Date : startDate.AddDays(1);
            component.Properties.Add(NewLine(
                $"DTSTART;VALUE=DATE:{startDate:yyyyMMdd}", "DTSTART", startDate.ToString("yyyyMMdd")));
            component.Properties.Add(NewLine(
                $"DTEND;VALUE=DATE:{endDate:yyyyMMdd}", "DTEND", endDate.ToString("yyyyMMdd")));
        }
        else
        {
            var startValue = start.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var endValue = end.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            component.Properties.Add(NewLine($"DTSTART:{startValue}", "DTSTART", startValue));
            component.Properties.Add(NewLine($"DTEND:{endValue}", "DTEND", endValue));
        }
        component.Properties.Add(NewLine($"SUMMARY:{EscapeText(calendarEvent.Name)}", "SUMMARY", calendarEvent.Name));
        return component;
    }

    private static ContentLine NewLine(string raw, string name, string value) =>
        new(raw, name, value, Array.Empty<Parameter>());

    internal static string EscapeText(string? value) => (value ?? "")
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace(";", "\\;", StringComparison.Ordinal)
        .Replace(",", "\\,", StringComparison.Ordinal)
        .Replace("\r\n", "\\n", StringComparison.Ordinal)
        .Replace("\r", "\\n", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    private static Component Clone(Component source)
    {
        var clone = new Component(source.Name);
        clone.Properties.AddRange(source.Properties);
        foreach (var child in source.Children) clone.Children.Add(Clone(child));
        return clone;
    }

    internal static string WriteDocument(Document document)
    {
        var lines = new List<string>();
        AddComponentLines(document.Root, lines);
        return string.Join("\r\n", lines.SelectMany(FoldLine)) + "\r\n";
    }

    private static void AddComponentLines(Component component, List<string> lines)
    {
        lines.Add($"BEGIN:{component.Name}");
        lines.AddRange(component.Properties.Select(property => property.Raw));
        foreach (var child in component.Children) AddComponentLines(child, lines);
        lines.Add($"END:{component.Name}");
    }

    private static IReadOnlyList<string> FoldLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var currentBytes = 0;
        var continuation = false;
        foreach (var rune in line.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            var limit = continuation ? 74 : 75;
            if (current.Length > 0 && currentBytes + runeBytes > limit)
            {
                result.Add(current.ToString());
                current.Clear();
                currentBytes = 0;
                continuation = true;
            }
            current.Append(rune.ToString());
            currentBytes += runeBytes;
        }
        result.Add(current.ToString());
        for (var index = 1; index < result.Count; index++) result[index] = " " + result[index];
        return result;
    }

    internal sealed record Document(Component Root);

    internal sealed class Component
    {
        public Component(string name) => Name = name;
        public string Name { get; }
        public List<ContentLine> Properties { get; } = new();
        public List<Component> Children { get; } = new();
    }

    internal sealed class ContentLine
    {
        public ContentLine(string raw, string name, string value, IReadOnlyList<Parameter> parameters, string? prefix = null)
        {
            Raw = raw;
            Name = name;
            Value = value;
            Parameters = parameters;
            Prefix = prefix ?? $"{name}:";
        }

        public string Raw { get; }
        public string Name { get; }
        public string Value { get; }
        public string Prefix { get; }
        public IReadOnlyList<Parameter> Parameters { get; }

        public ContentLine WithValue(string value) => new(Prefix + value, Name, value, Parameters);

        public string? Parameter(string name) => Parameters.LastOrDefault(parameter =>
            parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

        public string TextValue()
        {
            var result = new StringBuilder();
            for (var index = 0; index < Value.Length; index++)
            {
                if (Value[index] == '\\' && index + 1 < Value.Length)
                {
                    var escaped = Value[++index];
                    result.Append(escaped is 'n' or 'N' ? '\n' : escaped);
                }
                else
                {
                    result.Append(Value[index]);
                }
            }
            return result.ToString();
        }
    }

    internal sealed record Parameter(string Name, string Value);
}
