using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Lädt Wetterdaten von Open-Meteo und cached erfolgreiche Abfragen für 30 Minuten.
/// Der <see cref="HttpClient"/> wird per Konstruktor injiziert und kann daher konfiguriert werden.
/// </summary>
public sealed class WeatherService : IWeatherService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] LocalDateTimeFormats =
    {
        "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd'T'HH:mm:ss"
    };

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<WeatherCacheKey, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<WeatherCacheKey, SemaphoreSlim> _keyLocks = new();

    public WeatherService(HttpClient httpClient)
        : this(httpClient, TimeSpan.FromSeconds(10), TimeProvider.System)
    {
    }

    /// <summary>
    /// Erstellt einen Wetterdienst mit konfigurierbarem Timeout und Zeitquelle.
    /// </summary>
    public WeatherService(HttpClient httpClient, TimeSpan timeout, TimeProvider timeProvider)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Das Timeout muss größer als null sein.");
        }

        Timeout = timeout;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Timeout einer einzelnen Open-Meteo-Anfrage. Der Standardwert beträgt 10 Sekunden.
    /// </summary>
    public TimeSpan Timeout { get; }

    public async Task<WeatherResult> GetWeatherAsync(
        double latitude,
        double longitude,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(latitude) || latitude is < -90 or > 90)
        {
            return WeatherResult.Failure("Breitengrad muss zwischen -90 und 90 liegen.");
        }

        if (!double.IsFinite(longitude) || longitude is < -180 or > 180)
        {
            return WeatherResult.Failure("Längengrad muss zwischen -180 und 180 liegen.");
        }

        var key = new WeatherCacheKey(latitude, longitude);
        if (TryGetCached(key, out var cached))
        {
            return cached;
        }

        // Pro Koordinatenpaar wird nur eine aktuelle Open-Meteo-Anfrage ausgeführt.
        var keyLock = _keyLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Eine andere Anfrage konnte den Cache während des Wartens füllen.
            if (TryGetCached(key, out cached))
            {
                return cached;
            }

            var result = await FetchWeatherAsync(latitude, longitude, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                _cache[key] = new CacheEntry(result, _timeProvider.GetUtcNow().Add(CacheDuration));
            }

            return result;
        }
        finally
        {
            keyLock.Release();
        }
    }

    private async Task<WeatherResult> FetchWeatherAsync(
        double latitude,
        double longitude,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(Timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(latitude, longitude));
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutSource.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return WeatherResult.Failure(
                    $"Open-Meteo antwortete mit HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            var payload = await response.Content.ReadFromJsonAsync<OpenMeteoResponse>(
                SerializerOptions,
                timeoutSource.Token).ConfigureAwait(false);

            if (payload is null)
            {
                return WeatherResult.Failure("Open-Meteo lieferte keine Wetterdaten.");
            }

            return WeatherResult.Success(MapResponse(payload));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WeatherResult.Failure(
                $"Die Wetterabfrage hat das Timeout von {Timeout.TotalSeconds:0.##} Sekunden überschritten.");
        }
        catch (HttpRequestException exception)
        {
            return WeatherResult.Failure($"Open-Meteo ist nicht erreichbar: {exception.Message}");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or ArgumentException)
        {
            return WeatherResult.Failure("Open-Meteo lieferte ungültige oder unvollständige Wetterdaten.");
        }
    }

    private bool TryGetCached(WeatherCacheKey key, out WeatherResult result)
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

        result = entry.Result;
        return true;
    }

    private static Uri BuildRequestUri(double latitude, double longitude)
    {
        var currentFields = "temperature_2m,apparent_temperature,relative_humidity_2m,precipitation,weather_code,is_day,wind_speed_10m,wind_direction_10m,wind_gusts_10m";
        var dailyFields = "weather_code,temperature_2m_max,temperature_2m_min,precipitation_sum,precipitation_probability_max,wind_speed_10m_max,wind_gusts_10m_max,wind_direction_10m_dominant,sunrise,sunset";

        var query = string.Join(
            "&",
            "latitude=" + Uri.EscapeDataString(latitude.ToString("R", CultureInfo.InvariantCulture)),
            "longitude=" + Uri.EscapeDataString(longitude.ToString("R", CultureInfo.InvariantCulture)),
            "current=" + Uri.EscapeDataString(currentFields),
            "daily=" + Uri.EscapeDataString(dailyFields),
            "timezone=auto",
            "forecast_days=7",
            "temperature_unit=celsius",
            "wind_speed_unit=kmh",
            "precipitation_unit=mm");

        return new Uri("https://api.open-meteo.com/v1/forecast?" + query, UriKind.Absolute);
    }

    private static WeatherData MapResponse(OpenMeteoResponse response)
    {
        var currentResponse = response.Current ?? throw new InvalidDataException("current fehlt.");
        var dailyResponse = response.Daily ?? throw new InvalidDataException("daily fehlt.");
        var utcOffsetSeconds = Required(response.UtcOffsetSeconds, "utc_offset_seconds");
        var offset = TimeSpan.FromSeconds(utcOffsetSeconds);

        var current = MapCurrent(currentResponse, offset);
        var daily = MapDaily(dailyResponse, offset);

        return new WeatherData(
            Required(response.Latitude, "latitude"),
            Required(response.Longitude, "longitude"),
            Required(response.Elevation, "elevation"),
            Required(response.TimeZone, "timezone"),
            utcOffsetSeconds,
            current,
            daily);
    }

    private static CurrentWeather MapCurrent(OpenMeteoCurrent response, TimeSpan offset)
    {
        var weatherCode = Required(response.WeatherCode, "current.weather_code");

        return new CurrentWeather(
            ParseLocalDateTime(Required(response.Time, "current.time"), offset),
            Required(response.Temperature2m, "current.temperature_2m"),
            Required(response.ApparentTemperature, "current.apparent_temperature"),
            Required(response.Precipitation, "current.precipitation"),
            weatherCode,
            DescribeWeatherCode(weatherCode),
            Required(response.WindSpeed10m, "current.wind_speed_10m"),
            Required(response.WindDirection10m, "current.wind_direction_10m"),
            Required(response.WindGusts10m, "current.wind_gusts_10m"),
            response.RelativeHumidity2m)
        {
            IsDay = response.IsDay,
        };
    }

    private static IReadOnlyList<WeatherDayForecast> MapDaily(OpenMeteoDaily response, TimeSpan offset)
    {
        var dates = Required(response.Time, "daily.time");
        var weatherCodes = Required(response.WeatherCode, "daily.weather_code");
        var minimumTemperatures = Required(response.Temperature2mMin, "daily.temperature_2m_min");
        var maximumTemperatures = Required(response.Temperature2mMax, "daily.temperature_2m_max");
        var precipitation = Required(response.PrecipitationSum, "daily.precipitation_sum");
        var precipitationProbability = Required(response.PrecipitationProbabilityMax, "daily.precipitation_probability_max");
        var maximumWind = Required(response.WindSpeed10mMax, "daily.wind_speed_10m_max");
        var maximumGusts = Required(response.WindGusts10mMax, "daily.wind_gusts_10m_max");
        var dominantWindDirections = Required(response.WindDirection10mDominant, "daily.wind_direction_10m_dominant");
        var sunrises = Required(response.Sunrise, "daily.sunrise");
        var sunsets = Required(response.Sunset, "daily.sunset");

        if (dates.Count == 0 ||
            weatherCodes.Count != dates.Count ||
            minimumTemperatures.Count != dates.Count ||
            maximumTemperatures.Count != dates.Count ||
            precipitation.Count != dates.Count ||
            precipitationProbability.Count != dates.Count ||
            maximumWind.Count != dates.Count ||
            maximumGusts.Count != dates.Count ||
            dominantWindDirections.Count != dates.Count ||
            sunrises.Count != dates.Count ||
            sunsets.Count != dates.Count)
        {
            throw new InvalidDataException("Die täglichen Wetterarrays haben unterschiedliche Längen.");
        }

        var forecasts = new List<WeatherDayForecast>(dates.Count);
        for (var index = 0; index < dates.Count; index++)
        {
            var weatherCode = Required(weatherCodes[index], $"daily.weather_code[{index}]");
            forecasts.Add(new WeatherDayForecast(
                ParseDate(Required(dates[index], $"daily.time[{index}]")),
                weatherCode,
                DescribeWeatherCode(weatherCode),
                Required(minimumTemperatures[index], $"daily.temperature_2m_min[{index}]"),
                Required(maximumTemperatures[index], $"daily.temperature_2m_max[{index}]"),
                Required(precipitation[index], $"daily.precipitation_sum[{index}]"),
                precipitationProbability[index],
                Required(maximumWind[index], $"daily.wind_speed_10m_max[{index}]"),
                Required(maximumGusts[index], $"daily.wind_gusts_10m_max[{index}]"),
                Required(dominantWindDirections[index], $"daily.wind_direction_10m_dominant[{index}]"),
                ParseOptionalLocalDateTime(sunrises[index], offset),
                ParseOptionalLocalDateTime(sunsets[index], offset)));
        }

        return forecasts;
    }

    private static double Required(double? value, string field) =>
        value ?? throw new InvalidDataException($"{field} fehlt.");

    private static int Required(int? value, string field) =>
        value ?? throw new InvalidDataException($"{field} fehlt.");

    private static string Required(string? value, string field) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidDataException($"{field} fehlt.") : value;

    private static IReadOnlyList<T> Required<T>(IReadOnlyList<T>? value, string field) =>
        value ?? throw new InvalidDataException($"{field} fehlt.");

    private static DateOnly ParseDate(string value)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new InvalidDataException($"Ungültiges Tagesdatum: {value}");
        }

        return date;
    }

    private static DateTimeOffset? ParseOptionalLocalDateTime(string? value, TimeSpan offset) =>
        string.IsNullOrWhiteSpace(value) ? null : ParseLocalDateTime(value, offset);

    private static DateTimeOffset ParseLocalDateTime(string value, TimeSpan offset)
    {
        if (!DateTime.TryParseExact(
                value,
                LocalDateTimeFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var localDateTime))
        {
            throw new InvalidDataException($"Ungültige lokale Zeit: {value}");
        }

        return new DateTimeOffset(localDateTime, offset);
    }

    private static string DescribeWeatherCode(int weatherCode) => weatherCode switch
    {
        0 => "Klar",
        1 => "Überwiegend klar",
        2 => "Teilweise bewölkt",
        3 => "Bedeckt",
        45 or 48 => "Nebel",
        51 or 53 => "Leichter bis mäßiger Sprühregen",
        55 => "Starker Sprühregen",
        56 or 57 => "Gefrierender Sprühregen",
        61 or 63 => "Leichter bis mäßiger Regen",
        65 => "Starker Regen",
        66 or 67 => "Gefrierender Regen",
        71 or 73 => "Leichter bis mäßiger Schneefall",
        75 => "Starker Schneefall",
        77 => "Schneegriesel",
        80 or 81 => "Leichte bis mäßige Regenschauer",
        82 => "Heftige Regenschauer",
        85 or 86 => "Schneeschauer",
        95 => "Gewitter",
        96 or 99 => "Gewitter mit Hagel",
        _ => "Unbekannter Wettercode"
    };

    private readonly record struct WeatherCacheKey(double Latitude, double Longitude);

    private sealed record CacheEntry(WeatherResult Result, DateTimeOffset ExpiresAt);

    private sealed class OpenMeteoResponse
    {
        [JsonPropertyName("latitude")]
        public double? Latitude { get; set; }

        [JsonPropertyName("longitude")]
        public double? Longitude { get; set; }

        [JsonPropertyName("elevation")]
        public double? Elevation { get; set; }

        [JsonPropertyName("utc_offset_seconds")]
        public int? UtcOffsetSeconds { get; set; }

        [JsonPropertyName("timezone")]
        public string? TimeZone { get; set; }

        [JsonPropertyName("current")]
        public OpenMeteoCurrent? Current { get; set; }

        [JsonPropertyName("daily")]
        public OpenMeteoDaily? Daily { get; set; }
    }

    private sealed class OpenMeteoCurrent
    {
        [JsonPropertyName("time")]
        public string? Time { get; set; }

        [JsonPropertyName("temperature_2m")]
        public double? Temperature2m { get; set; }

        [JsonPropertyName("apparent_temperature")]
        public double? ApparentTemperature { get; set; }

        [JsonPropertyName("relative_humidity_2m")]
        public double? RelativeHumidity2m { get; set; }

        [JsonPropertyName("precipitation")]
        public double? Precipitation { get; set; }

        [JsonPropertyName("weather_code")]
        public int? WeatherCode { get; set; }

        [JsonPropertyName("is_day")]
        public int? IsDay { get; set; }

        [JsonPropertyName("wind_speed_10m")]
        public double? WindSpeed10m { get; set; }

        [JsonPropertyName("wind_direction_10m")]
        public double? WindDirection10m { get; set; }

        [JsonPropertyName("wind_gusts_10m")]
        public double? WindGusts10m { get; set; }
    }

    private sealed class OpenMeteoDaily
    {
        [JsonPropertyName("time")]
        public List<string?>? Time { get; set; }

        [JsonPropertyName("weather_code")]
        public List<int?>? WeatherCode { get; set; }

        [JsonPropertyName("temperature_2m_min")]
        public List<double?>? Temperature2mMin { get; set; }

        [JsonPropertyName("temperature_2m_max")]
        public List<double?>? Temperature2mMax { get; set; }

        [JsonPropertyName("precipitation_sum")]
        public List<double?>? PrecipitationSum { get; set; }

        [JsonPropertyName("precipitation_probability_max")]
        public List<int?>? PrecipitationProbabilityMax { get; set; }

        [JsonPropertyName("wind_speed_10m_max")]
        public List<double?>? WindSpeed10mMax { get; set; }

        [JsonPropertyName("wind_gusts_10m_max")]
        public List<double?>? WindGusts10mMax { get; set; }

        [JsonPropertyName("wind_direction_10m_dominant")]
        public List<double?>? WindDirection10mDominant { get; set; }

        [JsonPropertyName("sunrise")]
        public List<string?>? Sunrise { get; set; }

        [JsonPropertyName("sunset")]
        public List<string?>? Sunset { get; set; }
    }
}
