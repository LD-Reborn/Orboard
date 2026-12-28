namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Go-kompatible Erkennung von Gerätetyp, Hersteller und Sprite-Icon.</summary>
public static class WolDeviceTypeClassifier
{
    private sealed record VendorInfo(string Name, string Type, string Icon);

    private static readonly Dictionary<string, VendorInfo> Oui = new()
    {
        ["b8:27:eb"] = new("Raspberry Pi Foundation", "raspberry", "raspberrypi"),
        ["dc:a6:32"] = new("Raspberry Pi Trading", "raspberry", "raspberrypi"),
        ["e4:5f:01"] = new("Raspberry Pi Trading", "raspberry", "raspberrypi"),
        ["28:cd:c1"] = new("Raspberry Pi Trading", "raspberry", "raspberrypi"),
        ["d8:3a:dd"] = new("Embest (Pi 1B)", "raspberry", "raspberrypi"),
        ["00:04:0e"] = new("AVM", "router", "avm"),
        ["d4:55:f7"] = new("AVM", "router", "avm"),
        ["48:5d:35"] = new("AVM", "router", "avm"),
        ["f4:12:ef"] = new("AVM", "smart", "avm"),
        ["00:11:32"] = new("Synology", "nas", "synology"),
        ["00:08:9b"] = new("QNAP", "nas", "qnap"),
        ["00:0c:29"] = new("VMware", "vm", ""),
        ["00:50:56"] = new("VMware", "vm", ""),
        ["00:16:3e"] = new("Xen", "vm", ""),
        ["00:12:47"] = new("Samsung", "", "samsung"),
        ["00:1a:8a"] = new("Samsung", "", "samsung"),
        ["00:21:4c"] = new("Samsung", "", "samsung"),
        ["3c:5f:01"] = new("Samsung", "", "samsung"),
        ["dc:71:44"] = new("Samsung", "", "samsung"),
        ["24:0a:64"] = new("Espressif", "smart", "esphome"),
        ["3c:71:bf"] = new("Espressif", "smart", "esphome"),
        ["84:cc:a2"] = new("Espressif", "smart", "esphome"),
        ["a0:20:a6"] = new("Espressif", "smart", "esphome"),
        ["00:1b:21"] = new("Intel", "", ""),
        ["3c:a0:67"] = new("Intel", "", ""),
        ["80:86:96"] = new("Intel", "", ""),
    };

    private static readonly Dictionary<string, string> ArtSymbole = new()
    {
        ["desktop"] = "desktop",
        ["laptop"] = "laptop",
        ["smartphone"] = "smartphone",
        ["tablet"] = "tablet",
        ["raspberry"] = "raspberrypi",
        ["nas"] = "nas",
        ["tv"] = "tv",
        ["router"] = "router",
        ["drucker"] = "drucker",
        ["lautsprecher"] = "lautsprecher",
        ["smart"] = "homeassistant",
        ["vm"] = "vm",
        ["unbekannt"] = "unbekannt",
    };

    private static readonly Dictionary<string, string> ArtNamen = new()
    {
        ["desktop"] = "Desktop-PC",
        ["laptop"] = "Notebook",
        ["smartphone"] = "Smartphone",
        ["tablet"] = "Tablet",
        ["raspberry"] = "Raspberry Pi",
        ["nas"] = "NAS",
        ["tv"] = "Fernseher",
        ["router"] = "Router",
        ["drucker"] = "Drucker",
        ["lautsprecher"] = "Lautsprecher",
        ["smart"] = "Smart Home",
        ["vm"] = "VM oder Container",
    };

    public static string TypeByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var n = name.ToLowerInvariant();
        var fields = n.Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        bool Field(string word) => fields.Contains(word, StringComparer.Ordinal);
        bool Has(params string[] words) => words.Any(word => n.Contains(word, StringComparison.Ordinal));

        if (Has("rasp", "pihole") || Field("pi") || n.StartsWith("pi-") || n.EndsWith("pi")) return "raspberry";
        if (Has("iphone", "ipod", "pixel", "galaxy", "smartphone", "oneplus", "redmi", "vivo", "motorola", "phone", "s21", "s22", "s23", "s24")) return "smartphone";
        if (Has("ipad", "tablet")) return "tablet";
        if (Has("macbook", "thinkpad", "notebook", "laptop", "probook", "elitebook", "surface", "latitude")) return "laptop";
        if (Has("desktop", "tower", "workstation", "gaming", "server") || Field("pc") || n.StartsWith("pc-") || n.EndsWith("-pc")) return "desktop";
        if (Has("nas", "freenas", "qnap", "synology", "diskstation", "openmediavault", "storage")) return "nas";
        if (Has("tv", "bravia", "shield", "kodi", "firetv")) return "tv";
        if (Field("fritz") || Field("fbox") || Has("router") || n.StartsWith("fritz.box")) return "router";
        if (Has("print", "drucker", "laserjet", "officejet")) return "drucker";
        if (Has("speaker", "sonos", "homepod", "echo-", "nest-")) return "lautsprecher";
        if (Has("homeassistant", "hassio", "homekit", "homebridge", "zigbee", "mqtt", "esphome", "tasmota", "shelly")) return "smart";
        if (Has("docker", "k3s", "k8s", "vm-", "-vm", "lxc", "proxmox")) return "vm";
        return "";
    }

    public static string TypeByOui(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac) || mac.Length < 8) return "";
        if (!Oui.TryGetValue(mac[..8].ToLowerInvariant(), out var info)) return "";
        if (!string.IsNullOrWhiteSpace(info.Type)) return info.Type;
        return string.Equals(info.Name, "Apple", StringComparison.OrdinalIgnoreCase) ? "smartphone" : "";
    }

    public static string VendorByOui(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac) || mac.Length < 8) return "";
        return Oui.TryGetValue(mac[..8].ToLowerInvariant(), out var info) ? info.Name : "";
    }

    public static string IconFor(string? mac, string? type)
    {
        if (!string.IsNullOrWhiteSpace(type) && type != "unbekannt" && ArtSymbole.TryGetValue(type, out var icon))
        {
            return icon;
        }
        if (!string.IsNullOrWhiteSpace(mac) && mac.Length >= 8 &&
            Oui.TryGetValue(mac[..8].ToLowerInvariant(), out var info) && !string.IsNullOrWhiteSpace(info.Icon))
        {
            return info.Icon;
        }
        return "unbekannt";
    }

    public static string TypeName(string? type) =>
        !string.IsNullOrWhiteSpace(type) && ArtNamen.TryGetValue(type, out var name) ? name : "";

    public static string Display(string? type, string? vendor)
    {
        var typeName = TypeName(type);
        if (string.IsNullOrWhiteSpace(vendor)) return typeName;
        if (type == "unbekannt" || vendor.Contains(typeName, StringComparison.OrdinalIgnoreCase)) return vendor;
        return $"{vendor} · {typeName}";
    }
}
