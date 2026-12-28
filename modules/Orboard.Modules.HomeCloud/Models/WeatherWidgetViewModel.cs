namespace Orboard.Modules.HomeCloud.Models;

/// <summary>Presentation model for the Go-style weather widget.</summary>
public sealed class WeatherWidgetViewModel
{
    public bool Available { get; set; }
    public bool NotConfigured { get; set; }
    public string Phase { get; set; } = "day";
    public string ConditionIcon { get; set; } = "cloud";
    public string ConditionText { get; set; } = "";
    public string Temperature { get; set; } = "";
    public string Apparent { get; set; } = "";
    public string Place { get; set; } = "";
    public string? Outdated { get; set; }
    public IReadOnlyList<WeatherDayViewModel> Days { get; set; } = [];
}

public sealed class WeatherDayViewModel
{
    public string Name { get; set; } = "";
    public string ConditionIcon { get; set; } = "cloud";
    public string ConditionText { get; set; } = "";
    public string Maximum { get; set; } = "";
    public string Minimum { get; set; } = "";
    public int? RainProbability { get; set; }
}
