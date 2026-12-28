using System.Text.Json;

namespace Orboard.Modules.HomeCloud.Models;

/// <summary>Gemeinsame Ordner- und Widget-Konfigurationsregeln für Notizen und Postit.</summary>
public static class NoteWidgetSettings
{
    public const string DefaultFolder = "Allgemein";

    public static string NormalizeFolder(string? value)
    {
        var folder = value?.Trim() ?? "";
        if (folder.Length == 0)
        {
            return DefaultFolder;
        }
        if (folder.Length > 100 || folder is "." or ".." || folder.Any(char.IsControl) ||
            folder.Contains('/') || folder.Contains('\\'))
        {
            throw new ArgumentException(
                "Der Ordnername darf höchstens 100 Zeichen lang sein und keine Pfadbestandteile enthalten.",
                nameof(value));
        }
        return folder;
    }

    public static string ReadFolder(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            return DefaultFolder;
        }
        try
        {
            using var document = JsonDocument.Parse(config);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("folder", out var folder) &&
                folder.ValueKind == JsonValueKind.String)
            {
                var isOrchardFolder = document.RootElement.TryGetProperty("contentItemId", out var contentItemId) &&
                    contentItemId.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(contentItemId.GetString());
                return isOrchardFolder
                    ? OrchardFolderName(folder.GetString())
                    : NormalizeFolder(folder.GetString());
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // Ungültige alte Konfigurationen fallen auf den Standardordner zurück.
        }
        return DefaultFolder;
    }

    /// <summary>True auch bei vorhandenem, aber ungültigem contentItemId; so bleibt die Bindung fail-closed.</summary>
    public static bool HasContentItemId(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(config);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("contentItemId", out _);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    public static string? ReadContentItemId(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(config);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("contentItemId", out var contentItemId) &&
                contentItemId.ValueKind == JsonValueKind.String)
            {
                var value = contentItemId.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch (JsonException)
        {
            // Die vorhanden, aber ungültige Bindung wird durch HasContentItemId markiert.
        }
        return null;
    }

    /// <summary>Liefert den separaten logischen Ordnernamen für den Read-only-YesSql-Fallback.</summary>
    public static string? ReadLegacyFolder(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(config);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (document.RootElement.TryGetProperty("legacyFolder", out var legacyFolder))
            {
                return legacyFolder.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(legacyFolder.GetString())
                    ? NormalizeFolder(legacyFolder.GetString())
                    : null;
            }

            var hasContentItemId = document.RootElement.TryGetProperty("contentItemId", out var contentItemId);
            if (hasContentItemId)
            {
                return null;
            }
            return document.RootElement.TryGetProperty("folder", out var folder) &&
                folder.ValueKind == JsonValueKind.String
                ? NormalizeFolder(folder.GetString())
                : null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return null;
        }
    }

    public static string FolderConfig(string? folder, string? contentItemId = null, string? legacyFolder = null)
    {
        var isOrchardFolder = !string.IsNullOrWhiteSpace(contentItemId);
        var folderName = isOrchardFolder ? OrchardFolderName(folder) : NormalizeFolder(folder);
        if (!isOrchardFolder)
        {
            return JsonSerializer.Serialize(new { folder = folderName });
        }

        var normalizedLegacyFolder = string.IsNullOrWhiteSpace(legacyFolder)
            ? null
            : NormalizeFolder(legacyFolder);
        return normalizedLegacyFolder is null
            ? JsonSerializer.Serialize(new { folder = folderName, contentItemId = contentItemId!.Trim() })
            : JsonSerializer.Serialize(new
            {
                folder = folderName,
                contentItemId = contentItemId!.Trim(),
                legacyFolder = normalizedLegacyFolder,
            });
    }

    /// <summary>Orchard-Titel dürfen auch Pfadzeichen enthalten; nur Legacy-Ordnernamen sind pfadbeschränkt.</summary>
    private static string OrchardFolderName(string? value) =>
        string.IsNullOrEmpty(value) ? DefaultFolder : value;

    public static bool FolderEquals(string? left, string? right)
    {
        try
        {
            return string.Equals(NormalizeFolder(left), NormalizeFolder(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
