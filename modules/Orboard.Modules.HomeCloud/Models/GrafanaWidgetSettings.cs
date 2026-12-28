using System.Text.Json;

namespace Orboard.Modules.HomeCloud.Models;

/// <summary>Validiert und liest die URL des öffentlichen Grafana-Dashboards.</summary>
public static class GrafanaWidgetSettings
{
    public const string DefaultUrl =
        "https://grafana.ld50.dev/public-dashboards/cc10145a9cc746609e2eb52b07328e41";

    public static string ReadUrl(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            return DefaultUrl;
        }
        try
        {
            using var document = JsonDocument.Parse(config);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("url", out var url) &&
                url.ValueKind == JsonValueKind.String)
            {
                return NormalizeUrl(url.GetString());
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // Eine alte oder beschädigte Konfiguration bleibt lesbar.
        }
        return DefaultUrl;
    }

    public static bool ReadBorderless(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(config);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("borderless", out var borderless) &&
                borderless.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string NormalizeUrl(string? value)
    {
        var url = string.IsNullOrWhiteSpace(value) ? DefaultUrl : value.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            throw new ArgumentException("Bitte eine gültige HTTPS-Grafana-URL ohne Zugangsdaten eingeben.",
                nameof(value));
        }
        return uri.AbsoluteUri;
    }
}
