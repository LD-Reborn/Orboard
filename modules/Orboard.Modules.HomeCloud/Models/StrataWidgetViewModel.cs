namespace Orboard.Modules.HomeCloud.Models;

public sealed class StrataWidgetViewModel
{
    public string StateLabel { get; set; } = "";
    public string StateDetail { get; set; } = "";
    public string MvSpeed { get; set; } = "";
    public string MvSpeedLabel { get; set; } = "";
    public string MvPrefill { get; set; } = "";
    public string MvPrefillLabel { get; set; } = "";
    public string CcSlotsText { get; set; } = "";
    public string CcMemText { get; set; } = "";
    public string? Error { get; set; }
}
