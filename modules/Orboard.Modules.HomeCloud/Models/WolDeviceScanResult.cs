namespace Orboard.Modules.HomeCloud.Models;

/// <summary>Ein Gerät, das bei der Netzsuche gefunden wurde.</summary>
public sealed class WolDeviceScanResult
{
    public string Name { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Type { get; set; } = "unbekannt";
    public string TypeName { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Display { get; set; } = "";
    public string NameField => Name == Ip ? "" : Name;
    public bool AlreadyAdded { get; set; }
}
