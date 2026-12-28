namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Symbolformen eines Links: Icon-Pack, hochgeladenes Bild, Ziel-Favicon oder Legacy-Unicode.</summary>
public static class LinkIcon
{
    public const string ImagePrefix = "image:";
    public const string PackPrefix = "pack:";
    public const string TablerPrefix = "tabler:";
    public const string FontAwesomePrefix = "fa:";
    public const string Favicon = "favicon";

    public static IReadOnlyList<LinkIconPackChoice> PackChoices { get; } =
    [
        new("link", "Link"), new("world", "Welt"), new("globe", "Globe"),
        new("server", "Server"), new("desktop", "Desktop"), new("laptop", "Notebook"),
        new("smartphone", "Smartphone"), new("tablet", "Tablet"), new("tv", "Fernseher"),
        new("router", "Router"), new("printer", "Drucker"), new("speaker", "Lautsprecher"),
        new("box", "Paket"), new("cloud", "Cloud"), new("database", "Datenbank"),
        new("shield", "Sicherheit"), new("music", "Musik"), new("book", "Buch"),
        new("settings", "Einstellungen"), new("home", "Startseite"), new("help", "Unbekannt"),
        new("nextcloud", "Nextcloud"), new("jellyfin", "Jellyfin"),
        new("homeassistant", "Home Assistant"), new("docker", "Docker"), new("linux", "Linux"),
        new("apple", "Apple"), new("google", "Google"), new("synology", "Synology"),
        new("qnap", "QNAP"),
    ];

    public static bool IsImage(string? value) =>
        value?.StartsWith(ImagePrefix, StringComparison.Ordinal) == true;

    public static string ImageUrl(string? value) =>
        IsImage(value) ? value![ImagePrefix.Length..] : "";

    public static bool IsValidImage(string? value) =>
        ImageUrl(value).StartsWith("/files/raw?path=LinkIcons/", StringComparison.OrdinalIgnoreCase);

    public static bool IsPack(string? value) =>
        value?.StartsWith(PackPrefix, StringComparison.Ordinal) == true;

    public static string PackKey(string? value) =>
        IsPack(value) ? value![PackPrefix.Length..] : "";

    public static bool IsValidPack(string? value) =>
        IsPack(value) && PackChoices.Any(choice =>
            string.Equals(choice.Key, PackKey(value), StringComparison.Ordinal));

    public static bool IsTabler(string? value) =>
        value?.StartsWith(TablerPrefix, StringComparison.Ordinal) == true;

    public static string TablerKey(string? value) =>
        IsTabler(value) ? value![TablerPrefix.Length..] : "";

    public static bool IsValidTabler(string? value) =>
        IsTabler(value) && TablerKey(value).Length > 0 && TablerKey(value).All(character =>
            char.IsAsciiLetterOrDigit(character) || character == '-');

    public static bool IsFontAwesome(string? value) =>
        value?.StartsWith(FontAwesomePrefix, StringComparison.Ordinal) == true;

    public static (string Style, string Key)? FontAwesomeParts(string? value)
    {
        if (!IsFontAwesome(value))
        {
            return null;
        }
        var parts = value![FontAwesomePrefix.Length..].Split(':', 2);
        if (parts.Length != 2 ||
            (parts[0] != "solid" && parts[0] != "regular" && parts[0] != "brands") ||
            parts[1].Length == 0 || parts[1].Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character != '-'))
        {
            return null;
        }
        return (parts[0], parts[1]);
    }

    public static bool IsValidFontAwesome(string? value) =>
        FontAwesomeParts(value) is not null;

    public static string FontAwesomeCssClass(string? value)
    {
        var parts = FontAwesomeParts(value);
        return parts is { } parsed ? $"fa-{parsed.Style} fa-{parsed.Key}" : "";
    }

    public static bool IsFavicon(string? value) =>
        string.Equals(value, Favicon, StringComparison.Ordinal);

    public static string UnicodeValue(string? value) =>
        IsImage(value) || IsFavicon(value) || IsPack(value) || IsTabler(value) || IsFontAwesome(value) ? "" : value ?? "";

    public static string? FaviconUrl(string? targetUrl)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }
        return $"{uri.GetLeftPart(UriPartial.Authority)}/favicon.ico";
    }
}

public sealed record LinkIconPackChoice(string Key, string Name);
