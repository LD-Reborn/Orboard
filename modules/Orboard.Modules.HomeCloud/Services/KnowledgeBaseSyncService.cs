using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement;
using OrchardCore.Contents;
using OrchardCore.Flows.Models;
using OrchardCore.Markdown.Models;
using OrchardCore.Title.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Synchronisiert veröffentlichte BagPart-Notizen in die eigene, freigegebene KB.</summary>
public sealed class KnowledgeBaseSyncService(
    KnowledgeBaseMcpClient client,
    KnowledgeBaseSecurityService security,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor)
{
    public Task SynchronizeAsync(ContentItem folder, CancellationToken cancellationToken = default) =>
        SynchronizeAsync(folder, null, cancellationToken);

    public async Task SynchronizeAsync(
        ContentItem folder, HomeCloudNoteFolderPart? settingsOverride, CancellationToken cancellationToken = default)
    {
        HomeCloudNoteFolderPart? settings = settingsOverride;
        if (settings is null)
        {
            if (!folder.TryGet<HomeCloudNoteFolderPart>(out var folderSettings))
            {
                return;
            }
            settings = folderSettings;
        }
        if (!settings.KnowledgeBaseSync)
        {
            return;
        }
        if (!folder.Published)
        {
            throw new InvalidOperationException("KB-Synchronisation ist nur für veröffentlichte ContentItems erlaubt.");
        }
        if (string.IsNullOrWhiteSpace(settings.KnowledgeBaseUrl))
        {
            throw new InvalidOperationException("Für die KB-Synchronisation fehlt die MCP-URL.");
        }
        if (!folder.TryGet<BagPart>(out var bag))
        {
            throw new InvalidOperationException("Dem zu synchronisierenden Ordner fehlt das BagPart.");
        }

        var principal = await AuthorizeFolderAsync(folder, bag);
        security.Validate(settings.KnowledgeBaseUrl, settings.KnowledgeBaseTokenEnv, settings.KnowledgeBaseName);
        var token = ReadToken(settings.KnowledgeBaseTokenEnv);
        var folderTag = $"homecloud-folder:{folder.ContentItemId}";
        var existing = await ListExistingAsync(settings, token, folderTag, cancellationToken);
        await EnsureNoPendingAsync(settings, token, folderTag, existing, cancellationToken);
        var desired = ReadDesiredNotes(bag, folderTag);
        var matchedIds = new HashSet<long>();
        foreach (var note in desired)
        {
            var current = existing.FirstOrDefault(item => HasTag(item.Tags, $"homecloud-note:{note.ContentItemId}"));
            if (current is not null)
            {
                matchedIds.Add(current.Id);
            }
        }

        // Berechtigungen für alle späteren Mutationen vor dem ersten Write prüfen.
        if (existing.Any(item => !matchedIds.Contains(item.Id)) &&
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.DeleteContent, folder))
        {
            throw new InvalidOperationException("Zum Löschen veralteter KB-Notizen fehlt DeleteContent.");
        }

        foreach (var note in desired)
        {
            var noteTag = $"homecloud-note:{note.ContentItemId}";
            var current = existing.FirstOrDefault(item => HasTag(item.Tags, noteTag));
            if (current is null)
            {
                var added = await CallAsync(settings, token, "add", new JsonObject
                {
                    ["title"] = note.Title,
                    ["content"] = note.Markdown,
                    ["tags"] = note.Tags,
                }, cancellationToken);
                if (IsTextOnlyResult(added))
                {
                    // Text-only-Adds haben keine ID. Ein erneutes Listen stellt die
                    // ID sicher, bevor der nächste Sync oder ein Delete läuft.
                    var refreshed = await ListExistingAsync(settings, token, folderTag, cancellationToken);
                    var created = refreshed.FirstOrDefault(item => HasTag(item.Tags, noteTag));
                    if (created is null)
                    {
                        throw new InvalidOperationException("Das KB-Add konnte nicht per Liste bestätigt werden.");
                    }
                    matchedIds.Add(created.Id);
                    continue;
                }
                EnsureWriteCompleted(added, "add");
                continue;
            }

            var updated = await CallAsync(settings, token, "update", new JsonObject
            {
                ["id"] = current.Id,
                ["title"] = note.Title,
                ["content"] = note.Markdown,
                ["tags"] = note.Tags,
            }, cancellationToken);
            EnsureWriteCompleted(updated, "update");
        }

        // Löschen erfolgt erst nach erfolgreichem Add/Update und nur für managed entries.
        foreach (var item in existing.Where(item => !matchedIds.Contains(item.Id)))
        {
            var deleted = await CallAsync(settings, token, "delete", new JsonObject { ["id"] = item.Id }, cancellationToken);
            EnsureWriteCompleted(deleted, "delete");
        }
    }

    /// <summary>Entfernt nach Unpublish/Entfernen nur ausdrücklich verwaltete KB-Einträge.</summary>
    public Task RemoveAsync(ContentItem folder, CancellationToken cancellationToken = default) =>
        RemoveAsync(folder, null, cancellationToken);

    public async Task RemoveAsync(
        ContentItem folder, HomeCloudNoteFolderPart? settingsOverride, CancellationToken cancellationToken = default)
    {
        HomeCloudNoteFolderPart? settings = settingsOverride;
        if (settings is null)
        {
            if (!folder.TryGet<HomeCloudNoteFolderPart>(out var folderSettings))
            {
                return;
            }
            settings = folderSettings;
        }
        if (string.IsNullOrWhiteSpace(settings.KnowledgeBaseUrl))
        {
            if (settings.KnowledgeBaseSync || settingsOverride is not null)
            {
                throw new InvalidOperationException("Für die KB-Bereinigung fehlt die MCP-URL.");
            }
            return;
        }
        var principal = await AuthorizeRemoveAsync(folder);
        security.Validate(settings.KnowledgeBaseUrl, settings.KnowledgeBaseTokenEnv, settings.KnowledgeBaseName);
        var token = ReadToken(settings.KnowledgeBaseTokenEnv);
        var folderTag = $"homecloud-folder:{folder.ContentItemId}";
        var existing = await ListExistingAsync(settings, token, folderTag, cancellationToken);
        await EnsureNoPendingAsync(settings, token, folderTag, existing, cancellationToken);
        foreach (var item in existing)
        {
            var deleted = await CallAsync(settings, token, "delete", new JsonObject { ["id"] = item.Id }, cancellationToken);
            EnsureWriteCompleted(deleted, "delete");
        }
    }

    private async Task<ClaimsPrincipal> AuthorizeFolderAsync(ContentItem folder, BagPart bag)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true ||
            !IsOwnedBy(folder, principal) ||
            !await authorizationService.AuthorizeAsync(principal, HomeCloudPermissions.ManageKnowledgeBase) ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, folder) ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.ViewContent, folder))
        {
            throw new InvalidOperationException("Für die KB-Synchronisation fehlen Orchard-Berechtigungen.");
        }
        foreach (var item in bag.ContentItems.Where(item =>
                     string.Equals(item.ContentType, NoteContentTypes.Note, StringComparison.Ordinal)))
        {
            if (!IsOwnedBy(item, principal) ||
                !await authorizationService.AuthorizeAsync(principal, CommonPermissions.ViewContent, item) ||
                !await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, item))
            {
                throw new InvalidOperationException("Für eine enthaltene Notiz fehlen Orchard-Berechtigungen.");
            }
        }
        return principal;
    }

    private async Task<ClaimsPrincipal> AuthorizeRemoveAsync(ContentItem folder)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true ||
            !IsOwnedBy(folder, principal) ||
            !await authorizationService.AuthorizeAsync(principal, HomeCloudPermissions.ManageKnowledgeBase) ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.ViewContent, folder) ||
            !await authorizationService.AuthorizeAsync(principal, CommonPermissions.DeleteContent, folder))
        {
            throw new InvalidOperationException("Für die KB-Bereinigung fehlen Orchard-Berechtigungen.");
        }
        return principal;
    }

    private static bool IsOwnedBy(ContentItem item, ClaimsPrincipal principal)
    {
        var userId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (item.TryGet<HomeCloudNoteFolderPart>(out var part) &&
            !string.IsNullOrWhiteSpace(part.OwnerUserId))
        {
            return string.Equals(part.OwnerUserId, userId, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(item.Owner) ||
                 string.Equals(item.Owner, userId, StringComparison.Ordinal));
        }
        return string.Equals(item.Owner, userId, StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<KnowledgeBaseEntry>> ListExistingAsync(
        HomeCloudNoteFolderPart settings, string? token, string folderTag,
        CancellationToken cancellationToken)
    {
        JsonArray? notes = null;
        var limit = 1000;
        while (true)
        {
            var result = await CallAsync(settings, token, "list", new JsonObject
            {
                ["tag"] = folderTag,
                ["limit"] = limit,
            }, cancellationToken);
            if (result is not JsonObject resultObject || resultObject["notes"] is not JsonArray currentNotes)
            {
                throw new InvalidOperationException("Die KB-Liste hat ein unerwartetes Format.");
            }
            notes = currentNotes;
            if (notes.Count < limit)
            {
                break;
            }
            if (limit >= 100000)
            {
                throw new InvalidOperationException("Die KB-Liste ist zu groß für eine vollständige Bereinigung.");
            }
            limit *= 2;
        }
        if (notes is null)
        {
            throw new InvalidOperationException("Die KB-Liste wurde nicht geliefert.");
        }

        var entries = new List<KnowledgeBaseEntry>();
        foreach (var node in notes)
        {
            if (node is not JsonObject item)
            {
                throw new InvalidOperationException("Die KB-Liste enthält einen ungültigen Eintrag.");
            }
            var id = Int64(item["id"]);
            var tags = Text(item["tags"]) ?? "";
            if (!HasTag(tags, folderTag) || !HasManagedNoteTag(tags))
            {
                continue;
            }
            if (id is null)
            {
                throw new InvalidOperationException("Ein verwalteter KB-Eintrag hat keine ID.");
            }
            entries.Add(new KnowledgeBaseEntry(id.Value, tags));
        }
        return entries;
    }

    private async Task EnsureNoPendingAsync(
        HomeCloudNoteFolderPart settings, string? token, string folderTag,
        IReadOnlyList<KnowledgeBaseEntry> existing, CancellationToken cancellationToken)
    {
        var result = await CallAsync(settings, token, "pending", new JsonObject(), cancellationToken);
        if (result is not JsonObject resultObject || resultObject["pending"] is not JsonArray pending)
        {
            throw new InvalidOperationException("Die KB-Pending-Liste hat ein unerwartetes Format.");
        }
        foreach (var node in pending)
        {
            if (node is not JsonObject entry)
            {
                throw new InvalidOperationException("Die KB-Pending-Liste enthält einen ungültigen Eintrag.");
            }
            var payload = PendingPayload(entry["payload"]);
            if (payload is not JsonObject payloadObject)
            {
                throw new InvalidOperationException("Ein KB-Pending-Eintrag hat kein gültiges Payload.");
            }
            var tags = Text(payloadObject["tags"]) ?? "";
            if (HasTag(tags, folderTag))
            {
                throw new InvalidOperationException("Für diesen Ordner liegt bereits eine KB-Freigabe an.");
            }
            var id = Int64(payloadObject["id"]);
            if (Text(payloadObject["op"]) == "delete" && id is not null &&
                existing.Any(item => item.Id == id.Value))
            {
                throw new InvalidOperationException("Für diese KB-Löschung liegt bereits eine Freigabe an.");
            }
        }
    }

    private static JsonNode? PendingPayload(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var json))
        {
            try
            {
                return JsonNode.Parse(json);
            }
            catch (System.Text.Json.JsonException exception)
            {
                throw new InvalidOperationException("Ein KB-Pending-Payload ist kein gültiges JSON.", exception);
            }
        }
        return node;
    }

    private static IReadOnlyList<DesiredNote> ReadDesiredNotes(BagPart bag, string folderTag)
    {
        var result = new List<DesiredNote>();
        foreach (var item in bag.ContentItems)
        {
            if (!string.Equals(item.ContentType, NoteContentTypes.Note, StringComparison.Ordinal))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(item.ContentItemId))
            {
                throw new InvalidOperationException("Eine enthaltene Notiz hat keine ContentItem-ID.");
            }
            var title = item.TryGet<TitlePart>(out var titlePart) &&
                !string.IsNullOrWhiteSpace(titlePart.Title)
                ? titlePart.Title
                : item.DisplayText;
            if (string.IsNullOrWhiteSpace(title))
            {
                title = "Notiz";
            }
            var markdown = item.TryGet<MarkdownBodyPart>(out var bodyPart)
                ? bodyPart.Markdown ?? ""
                : "";
            result.Add(new DesiredNote(item.ContentItemId, title, markdown,
                $"homecloud, {folderTag}, homecloud-note:{item.ContentItemId}"));
        }
        return result;
    }

    private Task<JsonNode?> CallAsync(
        HomeCloudNoteFolderPart settings, string? token, string tool, JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.KnowledgeBaseName))
        {
            arguments["kb"] = settings.KnowledgeBaseName;
        }
        return client.CallToolAsync(settings.KnowledgeBaseUrl, token, tool, arguments, cancellationToken);
    }

    private static string? ReadToken(string? environmentName)
    {
        if (string.IsNullOrWhiteSpace(environmentName))
        {
            return null;
        }
        var token = Environment.GetEnvironmentVariable(environmentName);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Die konfigurierte KB-Token-Umgebungsvariable ist nicht gesetzt.");
        }
        return token;
    }

    private static void EnsureWriteCompleted(JsonNode? result, string tool)
    {
        if (result is not JsonObject writeResult)
        {
            throw new InvalidOperationException("Die KB hat keinen Schreib-Result geliefert.");
        }
        if (IsTextOnly(writeResult))
        {
            // Auch Update/Delete brauchen eine strukturierte Bestätigung.
            // Arbiträre Textantworten wie "not found" gelten nicht als Erfolg.
            throw new InvalidOperationException($"Das KB-Tool '{tool}' lieferte keine strukturierte Erfolgsbestätigung.");
        }
        if (writeResult["status"]?.GetValue<string>() == "pending")
        {
            throw new InvalidOperationException("Die KB verlangt eine Freigabe; die Synchronisation wurde nicht fortgesetzt.");
        }

        var succeeded = tool switch
        {
            "add" => Int64(writeResult["id"]) is not null,
            "update" => IsTrue(writeResult["updated"]),
            "delete" => IsTrue(writeResult["deleted"]),
            _ => false,
        };
        if (!succeeded)
        {
            throw new InvalidOperationException($"Das KB-Tool '{tool}' hat den Vorgang nicht bestätigt.");
        }
    }

    private static bool IsTextOnlyResult(JsonNode? result) =>
        result is JsonObject value && IsTextOnly(value);

    private static bool IsTextOnly(JsonObject value) =>
        value["textOnly"] is JsonValue textOnly && textOnly.TryGetValue<bool>(out var flag) && flag;

    private static bool IsTrue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var boolean) && boolean;

    private static bool HasManagedNoteTag(string? tags)
    {
        const string prefix = "homecloud-note:";
        return tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(tag => tag.StartsWith(prefix, StringComparison.Ordinal) && tag.Length > prefix.Length) == true;
    }

    private static bool HasTag(string? tags, string expected) =>
        tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(expected, StringComparer.Ordinal) == true;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Int64(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private sealed record KnowledgeBaseEntry(long Id, string Tags);
    private sealed record DesiredNote(string ContentItemId, string Title, string Markdown, string Tags);
}
