using System.Globalization;
using System.Text.Json;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Builds the same weather presentation data as the Go widget.</summary>
public static class WeatherWidgetViewModelFactory
{
    private const int ShownDays = 5;
    private static readonly TimeSpan Twilight = TimeSpan.FromMinutes(40);

    public static WeatherWidgetViewModel Create(
        WidgetInstance instance, object? weather, DateTimeOffset? now = null)
    {
        var model = new WeatherWidgetViewModel
        {
            Place = ReadLocation(instance.Config),
        };
        model.NotConfigured = string.IsNullOrWhiteSpace(model.Place);
        if (weather is not WeatherResult result || !result.IsSuccess || result.Data is null)
        {
            return model;
        }

        var data = result.Data;
        var current = data.Current;
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var phase = GetPhase(data, currentTime);
        var condition = Describe(current.WeatherCode, phase != "night");

        model.Available = true;
        model.Phase = phase;
        model.ConditionIcon = condition.Icon;
        model.ConditionText = condition.Text;
        model.Temperature = Degrees(current.TemperatureCelsius);
        model.Apparent = Degrees(current.ApparentTemperatureCelsius);
        if (currentTime - current.ObservedAt > TimeSpan.FromMinutes(30))
        {
            model.Outdated = current.ObservedAt.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        var local = currentTime.ToOffset(TimeSpan.FromSeconds(data.UtcOffsetSeconds));
        var today = DateOnly.FromDateTime(local.DateTime);
        var days = new List<WeatherDayViewModel>();
        foreach (var day in data.Daily)
        {
            if (day.Date < today || days.Count == ShownDays)
            {
                continue;
            }

            var dayCondition = Describe(day.WeatherCode, isDay: true);
            days.Add(new WeatherDayViewModel
            {
                Name = day.Date == today ? "Heute" : DayName(day.Date.DayOfWeek),
                ConditionIcon = dayCondition.Icon,
                ConditionText = dayCondition.Text,
                Maximum = Degrees(day.MaximumTemperatureCelsius),
                Minimum = Degrees(day.MinimumTemperatureCelsius),
                RainProbability = day.PrecipitationProbabilityPercent is { } rain
                    ? (int)Math.Round((double)rain, MidpointRounding.AwayFromZero)
                    : null,
            });
        }
        model.Days = days;
        return model;
    }

    private static string ReadLocation(string config)
    {
        try
        {
            using var document = JsonDocument.Parse(config);
            return document.RootElement.TryGetProperty("location", out var location) &&
                location.ValueKind == JsonValueKind.String
                ? location.GetString() ?? ""
                : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static string GetPhase(WeatherData data, DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromSeconds(data.UtcOffsetSeconds));
        var today = DateOnly.FromDateTime(local.DateTime);
        var day = data.Daily.FirstOrDefault(item => item.Date == today);
        if (day?.Sunrise is { } sunrise && day.Sunset is { } sunset)
        {
            var dayLength = sunset - sunrise;
            if (dayLength >= Twilight + Twilight && dayLength < TimeSpan.FromHours(24) - Twilight - Twilight)
            {
                if (DurationAbs(local - sunrise) <= Twilight) return "dawn";
                if (DurationAbs(local - sunset) <= Twilight) return "dusk";
                return local > sunrise && local < sunset ? "day" : "night";
            }
        }

        if (data.Current.IsDay is 1) return "day";
        if (data.Current.IsDay is 0) return "night";
        return local.Hour is >= 6 and < 18 ? "day" : "night";
    }

    private static TimeSpan DurationAbs(TimeSpan value) =>
        TimeSpan.FromTicks(Math.Abs(value.Ticks));

    private static (string Text, string Icon) Describe(int code, bool isDay)
    {
        var text = code switch
        {
            0 => "Klar",
            1 => "Meist klar",
            2 => "Teils bewölkt",
            3 => "Bedeckt",
            45 or 48 => "Nebel",
            51 or 53 or 55 => "Nieselregen",
            56 or 57 or 66 or 67 => "Gefrierender Regen",
            61 => "Leichter Regen",
            63 => "Regen",
            65 => "Starker Regen",
            71 => "Leichter Schneefall",
            73 or 77 => "Schneefall",
            75 => "Starker Schneefall",
            80 or 81 or 82 => "Regenschauer",
            85 or 86 => "Schneeschauer",
            95 => "Gewitter",
            96 or 99 => "Gewitter mit Hagel",
            _ => "Unbekannt",
        };
        var icon = code switch
        {
            0 or 1 => isDay ? "sun" : "moon",
            2 => isDay ? "cloud-sun" : "cloud-moon",
            3 => "cloud",
            45 or 48 => "fog",
            51 or 53 or 55 or 56 or 57 or 61 or 63 or 65 or 66 or 67 or 80 or 81 or 82 => "rain",
            71 or 73 or 75 or 77 or 85 or 86 => "snow",
            95 or 96 or 99 => "thunder",
            _ => "cloud",
        };
        return (text, icon);
    }

    private static string Degrees(double value)
    {
        var rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return rounded == 0
            ? "0°"
            : rounded.ToString(CultureInfo.InvariantCulture).Replace("-", "−") + "°";
    }

    private static string DayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => "So",
        DayOfWeek.Monday => "Mo",
        DayOfWeek.Tuesday => "Di",
        DayOfWeek.Wednesday => "Mi",
        DayOfWeek.Thursday => "Do",
        DayOfWeek.Friday => "Fr",
        DayOfWeek.Saturday => "Sa",
        _ => "",
    };
}
