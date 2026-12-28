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
                return NormalizeFolder(folder.GetString());
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // Ungültige alte Konfigurationen fallen auf den Standardordner zurück.
        }
        return DefaultFolder;
    }

    public static string FolderConfig(string? folder) =>
        JsonSerializer.Serialize(new { folder = NormalizeFolder(folder) });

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
