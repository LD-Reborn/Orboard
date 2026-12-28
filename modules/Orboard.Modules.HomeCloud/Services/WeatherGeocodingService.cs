using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Orboard.Modules.HomeCloud.Controllers;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Sucht Orte und ermittelt Ortsnamen für Koordinaten.</summary>
public sealed class WeatherGeocodingService(IHttpClientFactory httpClientFactory)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly SemaphoreSlim _reverseLock = new(1, 1);
    private DateTimeOffset _lastReverseRequest = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<WeatherPlaceChoice>> GeocodeAsync(
        string query, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(
            "https://geocoding-api.open-meteo.com/v1/search?name=" + Uri.EscapeDataString(query)
            + "&count=8&language=de&format=json",
            UriKind.Absolute);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await httpClientFactory.CreateClient("HomeCloudWeather").SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Open-Meteo Geocoding antwortete mit HTTP {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<GeocodingResponse>(JsonOptions, timeout.Token);
        var results = new List<WeatherPlaceChoice>();
        foreach (var item in payload?.Results ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name) ||
                item.Latitude is null || item.Longitude is null)
            {
                continue;
            }

            var latitude = item.Latitude.GetValueOrDefault();
            var longitude = item.Longitude.GetValueOrDefault();
            if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
                latitude is < -90 or > 90 || longitude is < -180 or > 180)
            {
                continue;
            }

            var location = string.Join(", ", new[] { item.Name.Trim(), item.Admin1, item.Country }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim()));
            results.Add(new WeatherPlaceChoice
            {
                Name = item.Name.Trim(),
                Latitude = latitude,
                Longitude = longitude,
                Admin1 = item.Admin1,
                Country = item.Country,
                CountryCode = item.CountryCode,
                Location = location,
            });
            if (results.Count == 8)
            {
                break;
            }
        }
        return results;
    }

    /// <summary>Ermittelt den nächsten Ort über Nominatim/OpenStreetMap.</summary>
    public async Task<WeatherPlaceChoice?> ReverseGeocodeAsync(
        double latitude, double longitude, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
            latitude is < -90 or > 90 || longitude is < -180 or > 180)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), "Ungültige Koordinaten.");
        }

        // Nominatim allows at most one request per second. Serialize reverse lookups
        // and keep the required pause even when several map clicks arrive together.
        await _reverseLock.WaitAsync(cancellationToken);
        try
        {
            var pause = TimeSpan.FromSeconds(1) - (DateTimeOffset.UtcNow - _lastReverseRequest);
            if (pause > TimeSpan.Zero)
            {
                await Task.Delay(pause, cancellationToken);
            }
            _lastReverseRequest = DateTimeOffset.UtcNow;

            var uri = new Uri(
                "https://nominatim.openstreetmap.org/reverse?format=jsonv2&addressdetails=1&accept-language=de&zoom=18&lat="
                + latitude.ToString("R", CultureInfo.InvariantCulture)
                + "&lon=" + longitude.ToString("R", CultureInfo.InvariantCulture),
                UriKind.Absolute);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "Orboard/1.0 (home dashboard)");
            using var response = await httpClientFactory.CreateClient("HomeCloudWeather").SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Nominatim antwortete mit HTTP {(int)response.StatusCode}.");
            }

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            using var payload = JsonDocument.Parse(json);
            var root = payload.RootElement;
            var displayName = StringProperty(root, "display_name");
            var name = StringProperty(root, "name");
            var address = root.TryGetProperty("address", out var addressElement) ? addressElement : default;

            string? AddressValue(params string[] names)
            {
                foreach (var propertyName in names)
                {
                    var value = StringProperty(address, propertyName);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
                return null;
            }

            var locality = FirstNonEmpty(
                AddressValue("city", "town", "village", "municipality", "hamlet"),
                name,
                AddressValue("county"));
            var state = AddressValue("state");
            var country = AddressValue("country");
            var location = BuildLocation(locality, state, country, displayName);
            if (string.IsNullOrWhiteSpace(location))
            {
                return null;
            }

            return new WeatherPlaceChoice
            {
                Name = locality ?? "",
                Latitude = latitude,
                Longitude = longitude,
                Admin1 = state,
                Country = country,
                CountryCode = AddressValue("country_code"),
                Location = location,
            };
        }
        finally
        {
            _reverseLock.Release();
        }
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string BuildLocation(string? locality, string? state, string? country, string? displayName)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(locality)) parts.Add(locality.Trim());
        if (!string.IsNullOrWhiteSpace(state) &&
            !string.Equals(state.Trim(), locality?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(state.Trim());
        }
        if (!string.IsNullOrWhiteSpace(country) &&
            !parts.Contains(country.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            parts.Add(country.Trim());
        }
        return parts.Count > 0 ? string.Join(", ", parts) : displayName?.Trim() ?? "";
    }
}
