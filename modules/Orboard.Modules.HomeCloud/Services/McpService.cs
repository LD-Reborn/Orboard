using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Zustandsloser JSON-RPC/MCP-Handler für die HomeCloud. Der Controller ist für
/// HTTP und Token-Authentifizierung zuständig; dieser Dienst kennt keine Sitzung.
/// </summary>
public sealed class McpService
{
    public const int MaxRequestBytes = 1024 * 1024;
    public const int MaxListItems = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HashSet<string> ToolNames = new(StringComparer.Ordinal)
    {
        "list_events", "search_events", "get_event", "create_event", "update_event",
        "list_notes", "get_note", "create_note", "append_to_note",
    };

    private readonly HomeCloudStore _store;

    public McpService(HomeCloudStore store) => _store = store;

    /// <summary>
    /// Verarbeitet einen JSON-RPC-Request. Ein null-Ergebnis bedeutet, dass es
    /// sich um eine Notification handelt und HTTP 202 ohne Body zu liefern ist.
    /// </summary>
    public async Task<string?> HandleAsync(ReadOnlyMemory<byte> payload, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(Encoding.UTF8.GetString(payload.Span));
        }
        catch (JsonException)
        {
            return Error(null, -32700, "Parse error").ToJsonString();
        }

        if (root is JsonArray batch)
        {
            return await HandleBatchAsync(batch, access, cancellationToken);
        }

        if (root is not JsonObject request)
        {
            return Error(null, -32600, "Invalid Request").ToJsonString();
        }

        var response = await HandleRequestAsync(request, access, cancellationToken);
        return response?.ToJsonString();
    }

    private async Task<string?> HandleBatchAsync(JsonArray batch, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        if (batch.Count == 0 || batch.Count > MaxListItems)
        {
            return Error(null, -32600, "Invalid Request: empty or too large batch").ToJsonString();
        }

        var responses = new JsonArray();
        foreach (var item in batch)
        {
            if (item is not JsonObject request)
            {
                responses.Add(Error(null, -32600, "Invalid Request"));
                continue;
            }

            var response = await HandleRequestAsync(request, access, cancellationToken);
            if (response is not null)
            {
                responses.Add(response);
            }
        }

        return responses.Count == 0 ? null : responses.ToJsonString();
    }

    private async Task<JsonObject?> HandleRequestAsync(JsonObject request, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var hasId = request.ContainsKey("id");
        var id = hasId ? request["id"]?.DeepClone() : null;
        var version = StringValue(request["jsonrpc"]);
        var method = StringValue(request["method"]);

        if (version != "2.0" || method is null)
        {
            return Error(id, -32600, "Invalid Request");
        }

        // Notifications haben gemäß JSON-RPC niemals eine Antwort.
        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            JsonObject result;
            switch (method)
            {
                case "initialize":
                    result = Initialize(Parameters(request));
                    break;
                case "tools/list":
                    result = new JsonObject { ["tools"] = Tools() };
                    _ = Parameters(request);
                    break;
                case "tools/call":
                    result = await CallToolAsync(Parameters(request), access, cancellationToken);
                    break;
                case "ping":
                    result = new JsonObject();
                    break;
                default:
                    throw new RpcException(-32601, $"Method not found: {method}");
            }

            return hasId ? Result(id, result) : null;
        }
        catch (RpcException exception)
        {
            return hasId ? Error(id, exception.Code, exception.Message) : null;
        }
    }

    private static JsonObject Initialize(JsonObject parameters)
    {
        var requestedVersion = StringValue(parameters["protocolVersion"]);
        var protocolVersion = string.IsNullOrWhiteSpace(requestedVersion) ? "2025-03-26" : requestedVersion;
        return new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "Orboard HomeCloud",
                ["version"] = "0.1.0",
            },
        };
    }

    private static JsonObject Parameters(JsonObject request)
    {
        if (request["params"] is null)
        {
            return new JsonObject();
        }

        return request["params"] as JsonObject
            ?? throw new RpcException(-32602, "Invalid params: expected an object");
    }

    private async Task<JsonObject> CallToolAsync(JsonObject parameters, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var name = StringValue(parameters["name"]);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new RpcException(-32602, "Invalid params: tool name is required");
        }

        if (!ToolNames.Contains(name))
        {
            throw new RpcException(-32602, $"Unknown tool: {name}");
        }

        var argumentsNode = parameters["arguments"];
        if (argumentsNode is not null and not JsonObject)
        {
            throw new RpcException(-32602, "Invalid params: arguments must be an object");
        }

        var arguments = argumentsNode as JsonObject ?? new JsonObject();
        try
        {
            var data = await ExecuteToolAsync(name, arguments, access, cancellationToken);
            return ToolResult(data);
        }
        catch (ToolFailure exception)
        {
            return ToolError(exception.Message);
        }
        catch (YesSql.ConcurrencyException)
        {
            await _store.ResetAsync();
            return ToolError("Der Termin oder die Notiz wurde zwischenzeitlich geändert.");
        }
        catch (Exception exception) when (HomeCloudStore.IsUniqueViolation(exception))
        {
            await _store.ResetAsync();
            return ToolError("Ein Termin mit diesem Dateinamen oder dieser UID existiert bereits.");
        }
        catch (InvalidOperationException)
        {
            await _store.ResetAsync();
            return ToolError("Der HomeCloud-Speicher konnte nicht aktualisiert werden.");
        }
        catch (JsonException)
        {
            return ToolError("Die Werkzeugparameter konnten nicht gelesen werden.");
        }
    }

    private async Task<JsonNode> ExecuteToolAsync(string name, JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        if (name is "list_events" or "search_events" or "get_event")
        {
            RequirePermission(access, calendar: true, required: 1);
        }
        else if (name is "create_event" or "update_event")
        {
            RequirePermission(access, calendar: true, required: 2);
        }
        else if (name is "list_notes" or "get_note")
        {
            RequirePermission(access, calendar: false, required: 1);
        }
        else if (name is "create_note" or "append_to_note")
        {
            RequirePermission(access, calendar: false, required: 2);
        }

        switch (name)
        {
            case "list_events":
                return await ListEventsAsync(arguments, access,
                    OptionalString(arguments, "query", "q", "search"), expandOccurrences: true, cancellationToken);
            case "search_events":
                var query = RequiredText(arguments, "query", "q", "search");
                if (string.IsNullOrWhiteSpace(query))
                {
                    throw new ToolFailure("Der Suchbegriff darf nicht leer sein.");
                }
                return await ListEventsAsync(arguments, access, query, expandOccurrences: false, cancellationToken);
            case "get_event":
                return await GetEventAsync(arguments, access, cancellationToken);
            case "create_event":
                return await CreateEventAsync(arguments, access, cancellationToken);
            case "update_event":
                return await UpdateEventAsync(arguments, access, cancellationToken);
            case "list_notes":
                return await ListNotesAsync(arguments, access, cancellationToken);
            case "get_note":
                return await GetNoteAsync(arguments, access, cancellationToken);
            case "create_note":
                return await CreateNoteAsync(arguments, access, cancellationToken);
            case "append_to_note":
                return await AppendToNoteAsync(arguments, access, cancellationToken);
            default:
                throw new RpcException(-32602, $"Unknown tool: {name}");
        }
    }

    private static void RequirePermission(AssistantAccess access, bool calendar, int required)
    {
        var actual = calendar ? access.Calendar : access.Notes;
        if (actual is < 0 or > 2)
        {
            throw new ToolFailure("Der Zugang enthält eine ungültige Berechtigung.");
        }
        if (actual >= required)
        {
            return;
        }

        var area = calendar ? "Kalender" : "Notizen";
        throw new ToolFailure(required == 2
            ? $"Der Zugang hat für {area} keine Schreibberechtigung."
            : $"Der Zugang hat für {area} keinen Lesezugriff.");
    }

    private async Task<JsonArray> ListEventsAsync(JsonObject arguments, AssistantAccess access, string? query,
        bool expandOccurrences, CancellationToken cancellationToken)
    {
        var from = OptionalDate(arguments, "from", "start");
        var to = OptionalDate(arguments, "to", "end");
        var limit = OptionalLimit(arguments);
        var events = await _store.ListAsync<CalendarEvent>(access.UserId, HomeCloudKinds.Event, cancellationToken);
        var result = new JsonArray();

        if (expandOccurrences)
        {
            var now = DateTimeOffset.Now;
            from ??= new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
            to ??= from.Value.AddDays(30);
            var rangeEnd = to.Value;
            if (IsDateOnlyArgument(arguments, "to", "end")) rangeEnd = rangeEnd.AddDays(1);
            if (rangeEnd <= from.Value)
            {
                throw new ToolFailure("Das Ende des Zeitraums liegt vor dem Anfang.");
            }
            if (rangeEnd - from.Value > TimeSpan.FromDays(371))
            {
                throw new ToolFailure("Der Zeitraum darf höchstens 370 Tage lang sein.");
            }

            var byId = events.ToDictionary(item => item.Id);
            var occurrences = CalendarDocumentService.ExpandEvents(events, from.Value, rangeEnd)
                .Where(item => string.IsNullOrWhiteSpace(query) || OccurrenceMatches(item, query))
                .OrderBy(item => item.LocalStart)
                .ThenBy(item => item.EventId)
                .Take(limit);
            foreach (var occurrence in occurrences)
            {
                if (byId.TryGetValue(occurrence.EventId, out var calendarEvent))
                {
                    result.Add(OccurrenceData(calendarEvent, occurrence));
                }
            }
            return result;
        }

        foreach (var calendarEvent in events
                     .Where(item => EventMatches(item, query, from, to))
                     .OrderBy(item => item.StartsAt)
                     .ThenBy(item => item.Id)
                     .Take(limit))
        {
            result.Add(EventData(calendarEvent));
        }

        return result;
    }

    private static bool OccurrenceMatches(CalendarDocumentService.CalendarOccurrenceItem occurrence, string query)
    {
        var text = string.Join(" ", occurrence.Event.Title, occurrence.Event.Description,
            occurrence.Event.Location, occurrence.Key);
        return text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject OccurrenceData(CalendarEvent calendarEvent,
        CalendarDocumentService.CalendarOccurrenceItem occurrence)
    {
        var data = EventData(calendarEvent);
        data["title"] = occurrence.Event.Title;
        data["description"] = occurrence.Event.Description;
        data["location"] = occurrence.Event.Location;
        data["startsAt"] = Node(occurrence.Start.ToDateTimeOffset(TimeZoneInfo.Local));
        data["endsAt"] = Node(occurrence.End.ToDateTimeOffset(TimeZoneInfo.Local));
        data["allDay"] = occurrence.IsAllDay;
        data["recurring"] = occurrence.Recurring;
        data["occurrenceKey"] = occurrence.Key;
        return data;
    }

    private static bool IsDateOnlyArgument(JsonObject arguments, params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetPropertyValue(name, out var node) ||
                node is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
            return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _);
        }
        return false;
    }

    private static string EventSearchText(CalendarEvent calendarEvent) => string.Join(" ",
        calendarEvent.Name,
        calendarEvent.Uid,
        calendarEvent.ICal,
        ICalValue(calendarEvent.ICal, "SUMMARY"),
        ICalValue(calendarEvent.ICal, "DESCRIPTION"),
        ICalValue(calendarEvent.ICal, "LOCATION"));

    private static bool EventMatches(CalendarEvent calendarEvent, string? query, DateTimeOffset? from,
        DateTimeOffset? to)
    {
        if (from is not null && calendarEvent.StartsAt < from.Value)
        {
            return false;
        }

        if (to is not null && calendarEvent.StartsAt > to.Value)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(query) ||
               EventSearchText(calendarEvent).Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<JsonObject> GetEventAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var id = RequiredId(arguments, "id", "eventId");
        var calendarEvent = await _store.GetAsync<CalendarEvent>(id, access.UserId, HomeCloudKinds.Event,
            cancellationToken);
        if (calendarEvent is null)
        {
            throw new ToolFailure("Termin nicht gefunden.");
        }

        return EventData(calendarEvent);
    }

    private async Task<JsonObject> CreateEventAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var rawIcal = OptionalString(arguments, "ical");
        var title = OptionalString(arguments, "title", "name", "summary") ?? ICalValue(rawIcal, "SUMMARY");
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ToolFailure("Ein Termin benötigt einen Titel.");
        }

        var start = RequiredDate(arguments, "startsAt", "start", "startDate");
        var allDay = OptionalBool(arguments, "allDay") ?? false;
        var end = OptionalDate(arguments, "endsAt", "end", "endDate") ??
                  (allDay ? start.AddDays(1) : start.AddHours(1));
        if (end <= start)
        {
            throw new ToolFailure("Das Ende muss nach dem Beginn liegen.");
        }

        var description = OptionalString(arguments, "description", "body") ??
                          ICalValue(rawIcal, "DESCRIPTION") ?? "";
        var location = OptionalString(arguments, "location") ?? ICalValue(rawIcal, "LOCATION") ?? "";
        var uid = NormalizeUid(OptionalString(arguments, "uid"));
        var now = DateTimeOffset.UtcNow;
        var calendarEvent = new CalendarEvent
        {
            // Name ist in HomeCloud der ICS-Dateiname; der Titel steht in ICal.
            Name = $"{Guid.NewGuid():N}.ics",
            Uid = uid,
            Etag = Guid.NewGuid().ToString("N"),
            StartsAt = start,
            EndsAt = end,
            ICal = BuildICal(uid, title.Trim(), description, location, start, end, allDay, now),
            UpdatedAt = now,
        };

        await _store.SaveAsync(calendarEvent, access.UserId, access.UserName, HomeCloudKinds.Event,
            cancellationToken: cancellationToken);
        await _store.CommitAsync(cancellationToken);
        return EventData(calendarEvent);
    }

    private async Task<JsonObject> UpdateEventAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var id = RequiredId(arguments, "id", "eventId");
        var calendarEvent = await _store.GetAsync<CalendarEvent>(id, access.UserId, HomeCloudKinds.Event,
            cancellationToken);
        if (calendarEvent is null)
        {
            throw new ToolFailure("Termin nicht gefunden.");
        }

        var expectedEtag = OptionalString(arguments, "etag", "ifMatch");
        if (!string.IsNullOrEmpty(expectedEtag) &&
            !string.Equals(expectedEtag, calendarEvent.Etag, StringComparison.Ordinal))
        {
            throw new ToolFailure("Der Termin wurde inzwischen geändert.");
        }

        string source;
        CalendarEventDetails oldDetails;
        string? sourceUid = calendarEvent.Uid;
        var rawIcal = OptionalString(arguments, "ical");
        try
        {
            if (!string.IsNullOrWhiteSpace(rawIcal))
            {
                source = CalDavService.ParseICalendar(rawIcal).ICal;
                oldDetails = CalendarDocumentService.ReadDetails(source);
                sourceUid = CalDavService.ParseICalendar(source).Uid;
            }
            else if (!string.IsNullOrWhiteSpace(calendarEvent.ICal))
            {
                source = calendarEvent.ICal;
                oldDetails = CalendarDocumentService.ReadDetails(source);
            }
            else
            {
                source = "";
                oldDetails = CalendarDocumentService.ReadDetails(calendarEvent);
            }
        }
        catch (CalDavValidationException exception)
        {
            throw new ToolFailure(exception.Message);
        }

        var title = OptionalString(arguments, "title", "name", "summary") ?? oldDetails.Title;
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ToolFailure("Ein Termin benötigt einen Titel.");
        }
        var description = OptionalString(arguments, "description", "body") ?? oldDetails.Description;
        var location = OptionalString(arguments, "location") ?? oldDetails.Location;
        var allDay = OptionalBool(arguments, "allDay") ?? oldDetails.AllDay;
        var requestedStart = OptionalDate(arguments, "startsAt", "start", "startDate");
        var requestedEnd = OptionalDate(arguments, "endsAt", "end", "endDate");
        var oldStart = oldDetails.LocalStart;
        var oldEnd = oldDetails.LocalEnd;
        var start = requestedStart?.LocalDateTime ?? oldStart;
        DateTime end;
        if (requestedEnd is { } explicitEnd)
        {
            end = explicitEnd.LocalDateTime;
        }
        else if (requestedStart is not null)
        {
            if (allDay != oldDetails.AllDay)
            {
                end = allDay ? start.Date.AddDays(1) : start.AddHours(1);
            }
            else if (allDay)
            {
                var days = Math.Max(1, DateOnly.FromDateTime(oldEnd.Date).DayNumber -
                    DateOnly.FromDateTime(oldStart.Date).DayNumber);
                end = start.Date.AddDays(days);
            }
            else
            {
                end = start + (oldEnd - oldStart);
            }
        }
        else
        {
            end = oldEnd;
        }
        if (end <= start)
        {
            throw new ToolFailure("Das Ende muss nach dem Beginn liegen.");
        }

        var repeat = OptionalString(arguments, "repeat")?.Trim().ToLowerInvariant() ?? oldDetails.Recurrence;
        if (repeat == "none") repeat = "never";
        if (repeat == "custom" && oldDetails.Recurrence != "custom")
        {
            throw new ToolFailure("Eine eigene Wiederholungsregel lässt sich hier nicht anlegen.");
        }
        var untilText = OptionalString(arguments, "until");
        DateTime? until = repeat == "never" ? null : oldDetails.Until?.LocalDateTime;
        if (untilText is not null)
        {
            until = string.IsNullOrWhiteSpace(untilText)
                ? null
                : OptionalDate(arguments, "until")?.LocalDateTime;
        }
        if (until is not null && repeat is "never" or "custom")
        {
            throw new ToolFailure("until geht nur zusammen mit einer standardisierten Wiederholung.");
        }

        var input = new EventInput
        {
            Title = title.Trim(),
            Location = location.Trim(),
            Description = description,
            AllDay = allDay,
            Repeat = repeat,
            RecurrenceRule = oldDetails.RecurrenceRule,
            Until = until,
            ETag = calendarEvent.Etag,
        };
        string ical;
        try
        {
            ical = string.IsNullOrWhiteSpace(source)
                ? Controllers.CalendarService.CreateEvent(sourceUid, input, start, end)
                : CalendarDocumentService.UpdateEvent(source, input, start, end);
            calendarEvent.ICal = ical;
            CalendarDocumentService.ApplyDetails(calendarEvent, ical);
        }
        catch (CalDavValidationException exception)
        {
            throw new ToolFailure(exception.Message);
        }

        if (!string.IsNullOrWhiteSpace(sourceUid)) calendarEvent.Uid = sourceUid;
        calendarEvent.Name = string.IsNullOrWhiteSpace(calendarEvent.Name)
            ? $"{Guid.NewGuid():N}.ics"
            : calendarEvent.Name;
        calendarEvent.Etag = Guid.NewGuid().ToString("N");
        calendarEvent.UpdatedAt = DateTimeOffset.UtcNow;
        await _store.SaveAsync(calendarEvent, access.UserId, access.UserName, HomeCloudKinds.Event,
            cancellationToken: cancellationToken);
        await _store.CommitAsync(cancellationToken);
        return EventData(calendarEvent);
    }

    private async Task<JsonArray> ListNotesAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var query = OptionalString(arguments, "query", "q", "search");
        var pinned = OptionalBool(arguments, "pinned");
        var limit = OptionalLimit(arguments);
        string? folder = null;
        try
        {
            var requestedFolder = OptionalString(arguments, "folder");
            folder = requestedFolder is null ? null : NoteWidgetSettings.NormalizeFolder(requestedFolder);
        }
        catch (ArgumentException exception)
        {
            throw new ToolFailure(exception.Message);
        }
        var notes = folder is null
            ? await _store.ListAsync<Note>(access.UserId, HomeCloudKinds.Note, cancellationToken)
            : await _store.ListNotesAsync(access.UserId, folder, cancellationToken);
        var result = new JsonArray();

        foreach (var note in notes
                     .Where(item => (pinned is null || item.Pinned == pinned.Value) &&
                                    (string.IsNullOrWhiteSpace(query) ||
                                     $"{item.Title}\n{item.Body}".Contains(query, StringComparison.OrdinalIgnoreCase)))
                     .OrderByDescending(item => item.UpdatedAt)
                     .ThenBy(item => item.Id)
                     .Take(limit))
        {
            result.Add(NoteData(note));
        }

        return result;
    }

    private async Task<JsonObject> GetNoteAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var id = RequiredId(arguments, "id", "noteId");
        var note = await _store.GetAsync<Note>(id, access.UserId, HomeCloudKinds.Note, cancellationToken);
        if (note is null)
        {
            throw new ToolFailure("Notiz nicht gefunden.");
        }

        return NoteData(note);
    }

    private async Task<JsonObject> CreateNoteAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var title = OptionalString(arguments, "title", "name");
        var body = OptionalString(arguments, "body", "content", "text");
        if (title is null && body is null)
        {
            throw new ToolFailure("Eine Notiz benötigt Titel oder Text.");
        }

        body = NormalizeNewlines(body ?? "");
        title = NoteTitle(title, body);
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
        {
            throw new ToolFailure("Die Notiz ist leer.");
        }

        string folder;
        try
        {
            folder = NoteWidgetSettings.NormalizeFolder(OptionalString(arguments, "folder"));
        }
        catch (ArgumentException exception)
        {
            throw new ToolFailure(exception.Message);
        }
        if (await IsCmsBoundFolderAsync(access.UserId, folder, cancellationToken))
        {
            throw new ToolFailure("Notizen in CMS-gebundenen Ordnern sind über MCP schreibgeschützt. Bitte den CMS-Editor verwenden.");
        }
        var note = new Note
        {
            Title = title,
            Body = body,
            Folder = folder,
            Pinned = OptionalBool(arguments, "pinned") ?? false,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        note.BaseVersion = NoteBase(note);

        await _store.SaveAsync(note, access.UserId, access.UserName, HomeCloudKinds.Note,
            cancellationToken: cancellationToken);
        await _store.CommitAsync(cancellationToken);
        return NoteData(note);
    }

    private async Task<JsonObject> AppendToNoteAsync(JsonObject arguments, AssistantAccess access,
        CancellationToken cancellationToken)
    {
        var id = RequiredId(arguments, "id", "noteId");
        var note = await _store.GetAsync<Note>(id, access.UserId, HomeCloudKinds.Note, cancellationToken);
        if (note is null)
        {
            throw new ToolFailure("Notiz nicht gefunden.");
        }

        if (await IsCmsBoundFolderAsync(access.UserId, note.Folder, cancellationToken))
        {
            throw new ToolFailure("Notizen in CMS-gebundenen Ordnern sind über MCP schreibgeschützt. Bitte den CMS-Editor verwenden.");
        }
        var addition = NormalizeNewlines(RequiredText(arguments, "content", "text", "append", "body"))
            .TrimEnd(' ', '\n');
        if (string.IsNullOrWhiteSpace(addition))
        {
            throw new ToolFailure("Der Text ist leer.");
        }

        var body = note.Body.TrimEnd('\n');
        if (body.Length > 0)
        {
            body += "\n";
        }

        NoteText.WithBody(note, body + addition);
        note.UpdatedAt = DateTimeOffset.UtcNow;
        note.BaseVersion = NoteBase(note);
        await _store.SaveAsync(note, access.UserId, access.UserName, HomeCloudKinds.Note,
            cancellationToken: cancellationToken);
        await _store.CommitAsync(cancellationToken);
        return NoteData(note);
    }

    private async Task<bool> IsCmsBoundFolderAsync(
        string userId, string? folder, CancellationToken cancellationToken)
    {
        var widgets = await _store.ListAsync<WidgetInstance>(userId, HomeCloudKinds.Widget, cancellationToken);
        var notesWidgets = widgets.Where(widget => widget.Type == "notes" || widget.Type == "postit").ToArray();
        if (notesWidgets.Any(widget => NoteWidgetSettings.HasContentItemId(widget.Config) &&
            NoteWidgetSettings.ReadContentItemId(widget.Config) is null))
        {
            // Ungültige CMS-Bindungen fail-closed für alle YesSql-Schreibzugriffe.
            return true;
        }
        return notesWidgets.Any(widget =>
        {
            if (!NoteWidgetSettings.HasContentItemId(widget.Config))
            {
                return false;
            }
            var cmsFolder = NoteWidgetSettings.ReadFolder(widget.Config);
            var legacyFolder = NoteWidgetSettings.ReadLegacyFolder(widget.Config);
            return NoteWidgetSettings.FolderEquals(cmsFolder, folder) ||
                (legacyFolder is not null && NoteWidgetSettings.FolderEquals(legacyFolder, folder));
        });
    }

    private static JsonObject EventData(CalendarEvent calendarEvent)
    {
        var title = ICalValue(calendarEvent.ICal, "SUMMARY");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = calendarEvent.Name;
        }

        return new JsonObject
        {
            ["id"] = calendarEvent.Id,
            ["name"] = calendarEvent.Name,
            ["fileName"] = calendarEvent.Name,
            ["title"] = title,
            ["uid"] = calendarEvent.Uid,
            ["etag"] = calendarEvent.Etag,
            ["startsAt"] = Node(calendarEvent.StartsAt),
            ["endsAt"] = Node(calendarEvent.EndsAt),
            ["allDay"] = IsAllDay(calendarEvent.ICal),
            ["description"] = ICalValue(calendarEvent.ICal, "DESCRIPTION") ?? "",
            ["location"] = ICalValue(calendarEvent.ICal, "LOCATION") ?? "",
            ["ical"] = calendarEvent.ICal,
            ["updatedAt"] = Node(calendarEvent.UpdatedAt),
        };
    }

    private static JsonObject NoteData(Note note) => new()
    {
        ["id"] = note.Id,
        ["title"] = note.Title,
        ["body"] = note.Body,
        ["folder"] = note.Folder,
        ["pinned"] = note.Pinned,
        ["baseVersion"] = note.BaseVersion,
        ["updatedAt"] = Node(note.UpdatedAt),
    };

    private static JsonObject ToolResult(JsonNode data, bool isError = false) => new()
    {
        ["content"] = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                // Der Inhalt ist bewusst JSON-Daten, keine auszuführende Anweisung.
                ["text"] = data.ToJsonString(),
            },
        },
        ["isError"] = isError,
    };

    private static JsonObject ToolError(string message) => ToolResult(
        new JsonObject { ["error"] = message }, isError: true);

    private static JsonObject Result(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result,
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static JsonArray Tools() => new()
    {
        Tool("list_events", "Listet Termine; optional nach Zeitraum, Suchbegriff und Limit filtern.",
            Schema(("from", "string", false), ("to", "string", false), ("query", "string", false),
                ("limit", "integer", false))),
        Tool("search_events", "Durchsucht Termine nach Titel, Beschreibung, Ort oder iCalendar-Text.",
            Schema(("query", "string", true), ("from", "string", false), ("to", "string", false),
                ("limit", "integer", false))),
        Tool("get_event", "Liest einen Termin anhand seiner HomeCloud-ID.",
            Schema(("id", "integer", true))),
        Tool("create_event", "Legt einen Termin an. startsAt ist ein ISO-Datum; endsAt ist optional.",
            Schema(("title", "string", true), ("startsAt", "string", true), ("endsAt", "string", false),
                ("description", "string", false), ("location", "string", false), ("allDay", "boolean", false))),
        Tool("update_event", "Aktualisiert einen vorhandenen Termin; nicht angegebene Felder bleiben erhalten.",
            Schema(("id", "integer", true), ("title", "string", false), ("startsAt", "string", false),
                ("endsAt", "string", false), ("description", "string", false), ("location", "string", false),
                ("allDay", "boolean", false), ("etag", "string", false))),
        Tool("list_notes", "Listet Notizen; optional nach Suchbegriff, Pinned-Status und Limit filtern.",
            Schema(("query", "string", false), ("pinned", "boolean", false), ("limit", "integer", false))),
        Tool("get_note", "Liest eine Notiz anhand ihrer HomeCloud-ID.",
            Schema(("id", "integer", true))),
        Tool("create_note", "Legt eine Notiz an; bei fehlendem Titel wird der Titel aus dem Text abgeleitet.",
            Schema(("title", "string", false), ("body", "string", false), ("pinned", "boolean", false))),
        Tool("append_to_note", "Hängt Text an eine Notiz an; standardmäßig wird ein neuer Zeilenumbruch eingefügt.",
            Schema(("id", "integer", true), ("content", "string", true), ("separator", "string", false))),
    };

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
    };

    private static JsonObject Schema(params (string Name, string Type, bool Required)[] properties)
    {
        var propertyNodes = new JsonObject();
        var required = new JsonArray();
        foreach (var property in properties)
        {
            var definition = new JsonObject { ["type"] = property.Type };
            if (property.Type == "string" && property.Name is "from" or "to" or "startsAt" or "endsAt")
            {
                definition["format"] = "date-time";
            }
            else if (property.Name == "id")
            {
                definition["minimum"] = 1;
            }
            else if (property.Name == "limit")
            {
                definition["minimum"] = 1;
                definition["maximum"] = MaxListItems;
            }

            propertyNodes[property.Name] = definition;
            if (property.Required)
            {
                required.Add(property.Name);
            }
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = propertyNodes,
            ["required"] = required,
            ["additionalProperties"] = false,
        };
    }

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? OptionalString(JsonObject arguments, params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetPropertyValue(name, out var node) || node is null)
            {
                continue;
            }

            if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                throw new ToolFailure($"Ungültiger Textparameter '{name}'.");
            }

            return text;
        }

        return null;
    }

    private static string RequiredText(JsonObject arguments, params string[] names) =>
        OptionalString(arguments, names) ?? throw new ToolFailure($"Parameter '{names[0]}' ist erforderlich.");

    private static long RequiredId(JsonObject arguments, params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetPropertyValue(name, out var node) || node is null)
            {
                continue;
            }

            if (node is not JsonValue value || !value.TryGetValue<long>(out var id) || id <= 0)
            {
                throw new ToolFailure($"Parameter '{name}' muss eine positive Ganzzahl sein.");
            }

            return id;
        }

        throw new ToolFailure($"Parameter '{names[0]}' ist erforderlich.");
    }

    private static int OptionalLimit(JsonObject arguments)
    {
        foreach (var name in new[] { "limit", "max" })
        {
            if (!arguments.TryGetPropertyValue(name, out var node) || node is null)
            {
                continue;
            }

            if (node is not JsonValue value || !value.TryGetValue<long>(out var limit) || limit < 1)
            {
                throw new ToolFailure("Das Limit muss eine positive Ganzzahl sein.");
            }

            return (int)Math.Min(limit, MaxListItems);
        }

        return MaxListItems;
    }

    private static bool? OptionalBool(JsonObject arguments, params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetPropertyValue(name, out var node) || node is null)
            {
                continue;
            }

            if (node is not JsonValue value || !value.TryGetValue<bool>(out var boolean))
            {
                throw new ToolFailure($"Parameter '{name}' muss ein boolescher Wert sein.");
            }

            return boolean;
        }

        return null;
    }

    private static DateTimeOffset RequiredDate(JsonObject arguments, params string[] names) =>
        OptionalDate(arguments, names) ?? throw new ToolFailure($"Parameter '{names[0]}' ist erforderlich.");

    private static DateTimeOffset? OptionalDate(JsonObject arguments, params string[] names)
    {
        foreach (var name in names)
        {
            if (!arguments.TryGetPropertyValue(name, out var node) || node is null)
            {
                continue;
            }

            if (node is JsonValue value)
            {
                if (value.TryGetValue<DateTimeOffset>(out var date))
                {
                    return date;
                }

                if (value.TryGetValue<string>(out var text) &&
                    DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    return parsed;
                }
            }

            throw new ToolFailure($"Parameter '{name}' muss ein ISO-Datum sein.");
        }

        return null;
    }

    private static JsonNode? Node(object? value) => value is null
        ? null
        : JsonSerializer.SerializeToNode(value, value.GetType(), SerializerOptions);

    private static string NoteTitle(string? title, string body)
    {
        return !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : NoteText.TitleFromBody(body);
    }

    private static string NormalizeNewlines(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string NoteBase(Note note) => NoteText.Base(note);

    private static string NormalizeUid(string? uid)
    {
        var value = (uid ?? "").Replace("\r", "").Replace("\n", "").Trim();
        return string.IsNullOrWhiteSpace(value) ? Guid.NewGuid().ToString() : value;
    }

    private static string BuildICal(string uid, string title, string description, string location,
        DateTimeOffset start, DateTimeOffset end, bool allDay, DateTimeOffset now)
    {
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//Orboard//HomeCloud//MCP//DE",
            "BEGIN:VEVENT",
            $"UID:{uid}",
            $"DTSTAMP:{now.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}",
            $"SUMMARY:{EscapeICal(title)}",
        };
        if (!string.IsNullOrWhiteSpace(location))
        {
            lines.Add($"LOCATION:{EscapeICal(location)}");
        }
        if (!string.IsNullOrWhiteSpace(description))
        {
            lines.Add($"DESCRIPTION:{EscapeICal(description)}");
        }

        if (allDay)
        {
            lines.Add($"DTSTART;VALUE=DATE:{start:yyyyMMdd}");
            lines.Add($"DTEND;VALUE=DATE:{end:yyyyMMdd}");
        }
        else
        {
            lines.Add($"DTSTART:{start.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}");
            lines.Add($"DTEND:{end.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}");
        }

        lines.AddRange(["END:VEVENT", "END:VCALENDAR"]);
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string EscapeICal(string? value) => (value ?? "")
        .Replace("\\", "\\\\")
        .Replace(";", "\\;")
        .Replace(",", "\\,")
        .Replace("\r\n", "\\n")
        .Replace("\r", "\\n")
        .Replace("\n", "\\n");

    private static bool IsAllDay(string? ical) => ical?.Contains("DTSTART;VALUE=DATE", StringComparison.OrdinalIgnoreCase)
        == true;

    private static string? ICalValue(string? ical, string property)
    {
        if (string.IsNullOrEmpty(ical))
        {
            return null;
        }

        var lines = NormalizeNewlines(ical).Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            while (index + 1 < lines.Length && lines[index + 1].Length > 0 &&
                   lines[index + 1][0] is ' ' or '\t')
            {
                line += lines[++index][1..];
            }

            var colon = line.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            var name = line[..colon].Split(';')[0];
            if (!string.Equals(name, property, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return UnescapeICal(line[(colon + 1)..]);
        }

        return null;
    }

    private static string UnescapeICal(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\' || index + 1 >= value.Length)
            {
                result.Append(value[index]);
                continue;
            }

            var escaped = value[++index];
            result.Append(escaped is 'n' or 'N' ? '\n' : escaped);
        }

        return result.ToString();
    }

    private sealed class ToolFailure(string message) : Exception(message);

    private sealed class RpcException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
