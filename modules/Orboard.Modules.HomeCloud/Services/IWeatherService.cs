using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Liefert aktuelles Wetter und eine Tagesprognose für ein Dashboard-Widget.
/// </summary>
public interface IWeatherService
{
    /// <summary>
    /// Ruft Open-Meteo serverseitig ab. Erfolgreiche Antworten werden für 30 Minuten zwischengespeichert.
    /// Ein Abbruch durch den Aufrufer wird als <see cref="OperationCanceledException"/> weitergereicht.
    /// </summary>
    /// <param name="latitude">Breitengrad zwischen -90 und 90.</param>
    /// <param name="longitude">Längengrad zwischen -180 und 180.</param>
    /// <param name="cancellationToken">Token zum Abbruch der Abfrage.</param>
    /// <returns>Ein Erfolgsergebnis mit Wetterdaten oder ein Fehlerergebnis mit einer lesbaren Fehlermeldung.</returns>
    Task<WeatherResult> GetWeatherAsync(
        double latitude,
        double longitude,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Ergebnis einer Wetterabfrage. Bei einem Fehler ist <see cref="Data"/> null und <see cref="Error"/> gesetzt.
/// </summary>
public sealed class WeatherResult
{
    private WeatherResult(WeatherData? data, string? error)
    {
        Data = data;
        Error = error;
    }

    public bool IsSuccess => Error is null;

    public WeatherData? Data { get; }

    public string? Error { get; }

    public static WeatherResult Success(WeatherData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new WeatherResult(data, null);
    }

    public static WeatherResult Failure(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            throw new ArgumentException("Ein Fehlertext ist erforderlich.", nameof(error));
        }

        return new WeatherResult(null, error);
    }
}

/// <summary>
/// Aktuelles Wetter und Tagesprognose für einen Ort.
/// Temperaturen sind in Grad Celsius, Wind in km/h und Niederschlag in mm angegeben.
/// </summary>
public sealed record WeatherData(
    double Latitude,
    double Longitude,
    double Elevation,
    string TimeZone,
    int UtcOffsetSeconds,
    CurrentWeather Current,
    IReadOnlyList<WeatherDayForecast> Daily);

/// <summary>
/// Aktuelle Wetterwerte zum angegebenen Beobachtungszeitpunkt.
/// </summary>
public sealed record CurrentWeather(
    DateTimeOffset ObservedAt,
    double TemperatureCelsius,
    double ApparentTemperatureCelsius,
    double PrecipitationMillimeters,
    int WeatherCode,
    string WeatherDescription,
    double WindSpeedKilometersPerHour,
    double WindDirectionDegrees,
    double WindGustKilometersPerHour,
    double? RelativeHumidityPercent)
{
    public int? IsDay { get; init; }
}

/// <summary>
/// Wetterdaten für einen einzelnen Tag.
/// </summary>
public sealed record WeatherDayForecast(
    DateOnly Date,
    int WeatherCode,
    string WeatherDescription,
    double MinimumTemperatureCelsius,
    double MaximumTemperatureCelsius,
    double PrecipitationMillimeters,
    int? PrecipitationProbabilityPercent,
    double MaximumWindSpeedKilometersPerHour,
    double MaximumWindGustKilometersPerHour,
    double DominantWindDirectionDegrees,
    DateTimeOffset? Sunrise,
    DateTimeOffset? Sunset);
