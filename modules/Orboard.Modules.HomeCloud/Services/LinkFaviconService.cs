using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Ermittelt das Favicon einer Zielseite serverseitig, inklusive HTML-Link-Fallback.</summary>
public sealed class LinkFaviconService(IHttpClientFactory httpClientFactory)
{
    private const int MaxHtmlBytes = 1024 * 1024;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private static readonly Regex LinkTagRegex = new(@"<link\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BaseTagRegex = new(@"<base\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AttributeRegex = new(
        "(?<name>[a-zA-Z_:][\\w:.-]*)\\s*=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<unquoted>[^\\s>]+))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, (string Url, DateTimeOffset Expires)> _cache = new();

    public async Task<string?> ResolveAsync(string? targetUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(target.Host))
        {
            return null;
        }

        var key = target.AbsoluteUri;
        if (_cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
        {
            return cached.Url;
        }

        var resolved = await ResolveCoreAsync(target, cancellationToken);
        if (_cache.Count > 500)
        {
            _cache.Clear();
        }
        _cache[key] = (resolved, DateTimeOffset.UtcNow.Add(CacheDuration));
        return resolved;
    }

    private async Task<string> ResolveCoreAsync(Uri target, CancellationToken cancellationToken)
    {
        var defaultFavicon = new Uri(target, "/favicon.ico").ToString();
        var client = httpClientFactory.CreateClient("HomeCloudLinkFavicons");

        // Bevorzuge die verbreitete Standardadresse, sofern sie tatsächlich ein Bild liefert.
        if (await IsImageResponseAsync(client, defaultFavicon, cancellationToken))
        {
            return defaultFavicon;
        }

        try
        {
            using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return defaultFavicon;
            }

            var html = await ReadLimitedStringAsync(response, cancellationToken);
            if (html is null)
            {
                return defaultFavicon;
            }

            var responseUri = response.RequestMessage?.RequestUri ?? target;
            var baseUri = ReadBaseUri(html, responseUri);
            var iconHref = ReadIconHref(html);
            if (!string.IsNullOrWhiteSpace(iconHref) &&
                TryResolveHttpUrl(baseUri, iconHref, out var iconUrl))
            {
                return iconUrl;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout der Zielseite: die Standardadresse bleibt als Fallback.
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            // Bei einem nicht lesbaren HTML-Dokument bleibt die Standardadresse bestehen.
        }

        return defaultFavicon;
    }

    private static async Task<bool> IsImageResponseAsync(
        HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            return string.IsNullOrWhiteSpace(mediaType) ||
                mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<string?> ReadLimitedStringAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await content.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }
            if (buffer.Length + read > MaxHtmlBytes)
            {
                return null;
            }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        var encoding = Encoding.UTF8;
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                // UTF-8 ist der übliche Fallback, wenn die Zeichenkodierung unbekannt ist.
            }
        }
        return encoding.GetString(buffer.ToArray());
    }

    private static Uri ReadBaseUri(string html, Uri responseUri)
    {
        foreach (Match tag in BaseTagRegex.Matches(html))
        {
            var attributes = ReadAttributes(tag);
            if (attributes.TryGetValue("href", out var href) &&
                TryResolveHttpUrl(responseUri, href, out var baseUrl) &&
                Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            {
                return baseUri;
            }
        }
        return responseUri;
    }

    private static string? ReadIconHref(string html)
    {
        string? appleTouchIcon = null;
        foreach (Match tag in LinkTagRegex.Matches(html))
        {
            var attributes = ReadAttributes(tag);
            if (!attributes.TryGetValue("rel", out var rel) ||
                !attributes.TryGetValue("href", out var href) || string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            var relations = rel.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (relations.Contains("icon"))
            {
                return href;
            }
            if (relations.Contains("apple-touch-icon") && appleTouchIcon is null)
            {
                appleTouchIcon = href;
            }
        }
        return appleTouchIcon;
    }

    private static Dictionary<string, string> ReadAttributes(Match tag)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attribute in AttributeRegex.Matches(tag.Value))
        {
            var value = attribute.Groups["double"].Success
                ? attribute.Groups["double"].Value
                : attribute.Groups["single"].Success
                    ? attribute.Groups["single"].Value
                    : attribute.Groups["unquoted"].Value;
            result[attribute.Groups["name"].Value] = WebUtility.HtmlDecode(value);
        }
        return result;
    }

    private static bool TryResolveHttpUrl(Uri baseUri, string? href, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(href) ||
            !Uri.TryCreate(baseUri, WebUtility.HtmlDecode(href), out var resolved) ||
            (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(resolved.Host))
        {
            return false;
        }
        url = resolved.ToString();
        return true;
    }
}
