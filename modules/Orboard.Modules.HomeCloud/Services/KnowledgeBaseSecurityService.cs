using Microsoft.Extensions.Configuration;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Erzwingt HTTPS, Host-Allowlist und eine Allowlist für Token-Environment-Namen.</summary>
public sealed class KnowledgeBaseSecurityService(IConfiguration configuration)
{
    public string NormalizeUrl(string? value)
    {
        var url = value?.Trim() ?? "";
        if (url.Length == 0)
        {
            return "";
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrWhiteSpace(uri.UserInfo) ||
            !string.IsNullOrWhiteSpace(uri.Query) || !string.IsNullOrWhiteSpace(uri.Fragment))
        {
            throw new ArgumentException("Die KB-MCP-URL muss HTTPS ohne Zugangsdaten, Query oder Fragment verwenden.");
        }

        var allowedHosts = Values("AllowedHosts");
        if (allowedHosts.Length == 0 ||
            !allowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase) &&
            !allowedHosts.Contains(uri.Authority, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Der KB-MCP-Host ist nicht für Orboard freigegeben.");
        }
        return uri.AbsoluteUri;
    }

    public string NormalizeTokenEnvironment(string? value)
    {
        var name = value?.Trim() ?? "";
        if (name.Length == 0)
        {
            return "";
        }
        if (name.Length > 200 || (!IsAsciiLetter(name[0]) && name[0] != '_') ||
            name.Skip(1).Any(character => !IsAsciiLetter(character) && !char.IsAsciiDigit(character) && character != '_'))
        {
            throw new ArgumentException("Der Name der Token-Umgebungsvariable ist ungültig.");
        }
        var allowed = Values("AllowedTokenEnvironments");
        if (!allowed.Contains(name, StringComparer.Ordinal))
        {
            throw new ArgumentException("Die Token-Umgebungsvariable ist nicht für Orboard freigegeben.");
        }
        return name;
    }

    public string NormalizeName(string? value)
    {
        var name = value?.Trim() ?? "";
        if (name.Length > 100 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Der KB-Name darf höchstens 100 Zeichen lang sein.");
        }
        var allowed = Values("AllowedKnowledgeBaseNames");
        // Ein leerer Name addressiert nur den Server-Default. Benannte KBs müssen
        // ausdrücklich in der Allowlist stehen; eine leere Allowlist erlaubt keine Auswahl.
        if (name.Length > 0 && !allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Der KB-Name ist nicht für Orboard freigegeben.");
        }
        return name;
    }

    public void Validate(string? url, string? tokenEnvironment, string? name)
    {
        NormalizeUrl(url);
        NormalizeTokenEnvironment(tokenEnvironment);
        NormalizeName(name);
    }

    private string[] Values(string key) =>
        configuration.GetSection($"KnowledgeBase:{key}").Get<string[]>() ?? [];

    private static bool IsAsciiLetter(char value) =>
        value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
}
