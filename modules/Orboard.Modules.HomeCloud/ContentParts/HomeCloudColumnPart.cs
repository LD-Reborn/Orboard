using OrchardCore.ContentManagement;

namespace Orboard.Modules.HomeCloud.ContentParts;

/// <summary>Höhen- und Sichtbarkeitseinstellungen einer HomeCloud-Spalte.</summary>
public sealed class HomeCloudColumnPart : ContentPart
{
    /// <summary>0 übernimmt die Höhe automatisch aus den enthaltenen Widgets.</summary>
    public int Height { get; set; }

    /// <summary>Vermeidet bei alten, noch nicht migrierten Spalten ein versehentliches Ausblenden.</summary>
    public bool Hidden { get; set; }
}
