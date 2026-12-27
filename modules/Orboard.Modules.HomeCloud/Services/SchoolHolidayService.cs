using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Eine Schulferie; das API-Enddatum ist inklusiv.</summary>
public sealed record SchoolHoliday(
    string Id,
    string Name,
    DateOnly StartDate,
    DateOnly EndDateInclusive,
    string? Type = null)
{
    /// <summary>Exklusives Enddatum für die Weitergabe an Kalender-APIs.</summary>
    public DateOnly EndDateExclusive => EndDateInclusive == DateOnly.MaxValue
        ? DateOnly.MaxValue
        : EndDateInclusive.AddDays(1);

    public bool Contains(DateOnly date) => date >= StartDate && date <= EndDateInclusive;
}

public sealed class SchoolHolidayOptions
{
    public bool Enabled { get; set; } = true;
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
    public int MaxCacheEntries { get; set; } = 256;
    public int MaxResponseBytes { get; set; } = 1024 * 1024;
}

public sealed class SchoolHolidayException : Exception
{
    public SchoolHolidayException(string message) : base(message)
    {
    }

    public SchoolHolidayException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public interface ISchoolHolidayService
{
    /// <summary>
    /// Lädt Schulferien für einen inclusive Zeitraum. Höchstens drei Jahre pro Aufruf;
    /// Erfolgreiche Antworten werden pro Service-Instanz cached.
    /// </summary>
    Task<IReadOnlyList<SchoolHoliday>> GetSchoolHolidaysAsync(
        GermanState state, DateOnly validFrom, DateOnly validTo,
        CancellationToken cancellationToken = default);

    void ClearCache();
}

/// <summary>
/// OpenHolidays-Client ohne neue Pakete. Der HttpClient wird injiziert; die Ziel-URL
/// ist fest auf HTTPS openholidaysapi.org gesetzt. Fehler werden explizit gemeldet,
/// damit Aufrufer optional auf lokale Feiertage zurückfallen können.
/// </summary>
public sealed class SchoolHolidayService : ISchoolHolidayService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly bool _enabled;
    private readonly TimeSpan _cacheDuration;
    private readonly TimeSpan _timeout;
    private readonly int _maxCacheEntries;
    private readonly int _maxResponseBytes;
    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<CacheKey, SemaphoreSlim> _keyLocks = new();

    public SchoolHolidayService(HttpClient httpClient)
        : this(httpClient, new SchoolHolidayOptions(), TimeProvider.System)
    {
    }

    public SchoolHolidayService(
        HttpClient httpClient, SchoolHolidayOptions? options = null, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        options ??= new SchoolHolidayOptions();
        if (options.CacheDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "CacheDuration muss größer als null sein.");
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Timeout muss größer als null sein.");
        }

        if (options.MaxCacheEntries <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxResponseBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        _enabled = options.Enabled;
        _cacheDuration = options.CacheDuration;
        _timeout = options.Timeout;
        _maxCacheEntries = options.MaxCacheEntries;
        _maxResponseBytes = options.MaxResponseBytes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsEnabled => _enabled;

    public async Task<IReadOnlyList<SchoolHoliday>> GetSchoolHolidaysAsync(
        GermanState state, DateOnly validFrom, DateOnly validTo,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        if (validTo < validFrom) throw new ArgumentException("validTo darf nicht vor validFrom liegen.", nameof(validTo));
        DateOnly maximumEnd;
        try
        {
            maximumEnd = validFrom.AddYears(3);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new ArgumentException("Der Zeitraum liegt am Ende des Datumsbereichs.", nameof(validTo), exception);
        }

        if (validTo > maximumEnd)
        {
            throw new ArgumentException("OpenHolidays erlaubt höchstens drei Jahre pro Aufruf.", nameof(validTo));
        }

        if (!_enabled) return ReadOnly<SchoolHoliday>([]);
        var key = new CacheKey(state, validFrom, validTo);
        if (TryGetCached(key, out var cached)) return cached;

        var keyLock = _keyLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(key, out cached)) return cached;
            var result = await FetchAsync(state, validFrom, validTo, cancellationToken).ConfigureAwait(false);
            Cache(key, result);
            return result;
        }
        finally
        {
            keyLock.Release();
        }
    }

    public void ClearCache() => _cache.Clear();

    private bool TryGetCached(CacheKey key, out IReadOnlyList<SchoolHoliday> result)
    {
        if (!_cache.TryGetValue(key, out var entry))
        {
            result = null!;
            return false;
        }

        if (entry.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            _cache.TryRemove(key, out _);
            result = null!;
            return false;
        }

        result = entry.Holidays;
        return true;
    }

    private void Cache(CacheKey key, IReadOnlyList<SchoolHoliday> holidays)
    {
        if (_cache.Count >= _maxCacheEntries && !_cache.ContainsKey(key))
        {
            // Der Cache ist bewusst klein; ein beliebiger älterer Eintrag darf entfernt werden.
            if (_cache.Keys.FirstOrDefault() is { } oldKey) _cache.TryRemove(oldKey, out _);
        }

        _cache[key] = new CacheEntry(holidays, _timeProvider.GetUtcNow().Add(_cacheDuration));
    }

    private async Task<IReadOnlyList<SchoolHoliday>> FetchAsync(
        GermanState state, DateOnly validFrom, DateOnly validTo, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(state, validFrom, validTo));
            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token).ConfigureAwait(false);
            ValidateFinalUri(response);
            if (!response.IsSuccessStatusCode)
            {
                throw new SchoolHolidayException(
                    $"OpenHolidays antwortete mit HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > _maxResponseBytes)
            {
                throw new SchoolHolidayException("Die OpenHolidays-Antwort überschreitet das Größenlimit.");
            }

            var payload = await ReadBoundedAsync(response.Content, _maxResponseBytes, timeoutSource.Token)
                .ConfigureAwait(false);
            OpenHolidaysHolidayResponse[]? message;
            try
            {
                message = JsonSerializer.Deserialize<OpenHolidaysHolidayResponse[]>(payload, SerializerOptions);
            }
            catch (JsonException exception)
            {
                throw new SchoolHolidayException("OpenHolidays lieferte kein gültiges JSON.", exception);
            }

            if (message is null) throw new SchoolHolidayException("OpenHolidays lieferte keine Antwort.");
            if (message.Length > 10_000) throw new SchoolHolidayException("Zu viele Schulferien in der API-Antwort.");
            return MapResponse(message, state, validFrom, validTo);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SchoolHolidayException(
                $"Die OpenHolidays-Abfrage hat das Timeout von {_timeout.TotalSeconds:0.##} Sekunden überschritten.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new SchoolHolidayException("OpenHolidays ist nicht erreichbar.", exception);
        }
        catch (SchoolHolidayException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or OverflowException)
        {
            throw new SchoolHolidayException("OpenHolidays lieferte ungültige oder unvollständige Ferien-Daten.", exception);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(
        HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maximumBytes)
            {
                throw new SchoolHolidayException("Die OpenHolidays-Antwort überschreitet das Größenlimit.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static void ValidateFinalUri(HttpResponseMessage response)
    {
        var uri = response.RequestMessage?.RequestUri;
        if (uri is null) return;
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("openholidaysapi.org", StringComparison.OrdinalIgnoreCase))
        {
            throw new SchoolHolidayException("OpenHolidays wurde auf eine unerwartete Ziel-URL umgeleitet.");
        }
    }

    private static Uri BuildRequestUri(GermanState state, DateOnly validFrom, DateOnly validTo)
    {
        var query = string.Join("&",
            "countryIsoCode=DE",
            "subdivisionCode=" + Uri.EscapeDataString(GermanHolidayCalendar.GetStateCode(state)),
            "languageIsoCode=DE",
            "validFrom=" + validFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "validTo=" + validTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return new Uri("https://openholidaysapi.org/SchoolHolidays?" + query, UriKind.Absolute);
    }

    private static IReadOnlyList<SchoolHoliday> MapResponse(
        IEnumerable<OpenHolidaysHolidayResponse> message,
        GermanState state,
        DateOnly validFrom,
        DateOnly validTo)
    {
        var result = new List<SchoolHoliday>();
        foreach (var item in message)
        {
            if (item is null) throw new InvalidDataException("OpenHolidays enthielt einen leeren Ferien-Eintrag.");
            var start = ParseDate(item.StartDate, "startDate");
            var end = ParseDate(item.EndDate, "endDate");
            if (end < start) throw new InvalidDataException("endDate liegt vor startDate.");
            if (end < validFrom || start > validTo) continue;
            if (start < validFrom) start = validFrom;
            if (end > validTo) end = validTo;

            var localizedName = item.Name?.FirstOrDefault(name =>
                name is not null && string.Equals(name.Language, "DE", StringComparison.OrdinalIgnoreCase)) ??
                item.Name?.FirstOrDefault(name => name is not null);
            var name = string.IsNullOrWhiteSpace(localizedName?.Text) ? "Schulferien" : localizedName.Text;
            var id = string.IsNullOrWhiteSpace(item.Id)
                ? $"{GermanHolidayCalendar.GetStateCode(state)}:{start:yyyy-MM-dd}:{end:yyyy-MM-dd}:{name}"
                : item.Id;
            result.Add(new SchoolHoliday(id, name, start, end, item.Type));
        }

        return ReadOnly(result.Distinct().OrderBy(holiday => holiday.StartDate)
            .ThenBy(holiday => holiday.EndDateInclusive).ThenBy(holiday => holiday.Name, StringComparer.Ordinal).ToList());
    }

    private static DateOnly ParseDate(string? value, string field)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            throw new InvalidDataException($"Ungültiges {field}.");
        }

        return date;
    }

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> values) =>
        new ReadOnlyCollection<T>(values.ToList());

    private readonly record struct CacheKey(GermanState State, DateOnly ValidFrom, DateOnly ValidTo);
    private sealed record CacheEntry(IReadOnlyList<SchoolHoliday> Holidays, DateTimeOffset ExpiresAt);

    private sealed class OpenHolidaysHolidayResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("startDate")]
        public string? StartDate { get; set; }

        [JsonPropertyName("endDate")]
        public string? EndDate { get; set; }

        [JsonPropertyName("name")]
        public List<OpenHolidaysLocalizedText>? Name { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }
    }

    private sealed class OpenHolidaysLocalizedText
    {
        [JsonPropertyName("language")]
        public string Language { get; set; } = string.Empty;

        [JsonPropertyName("text")]
        public string? Text { get; set; }
    }
}
