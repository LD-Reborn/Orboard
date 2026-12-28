using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Sendet Wake-on-LAN-Pakete und sucht IPv4-Adressen in der Linux-Nachbartabelle.
/// </summary>
public interface IWakeOnLanService
{
    /// <summary>
    /// Validiert eine MAC-Adresse und gibt sie als Großbuchstaben mit Doppelpunkten zurück,
    /// beispielsweise <c>AA:BB:CC:DD:EE:FF</c>. Zulässig sind zwölf Hexadezimalziffern,
    /// eine durchgehend mit Doppelpunkt, Bindestrich oder Punkt getrennte Form sowie
    /// die Cisco-Form <c>AABB.CCDD.EEFF</c>.
    /// </summary>
    string NormalizeMacAddress(string? macAddress);

    /// <summary>Versucht, eine MAC-Adresse zu validieren und zu normalisieren.</summary>
    bool TryNormalizeMacAddress(string? macAddress, out string normalizedMacAddress);

    /// <summary>
    /// Sendet ein 102-Byte-Magic-Paket per UDP an Port 9. Ohne Broadcast-Adresse wird
    /// <c>255.255.255.255</c> verwendet; eine optionale gespeicherte IPv4-Broadcast-Adresse
    /// wird strikt validiert.
    /// </summary>
    Task SendAsync(
        string macAddress,
        string? broadcastAddress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Sendet ein Magic-Paket für ein Dashboard-Gerät.</summary>
    Task SendAsync(
        WolDevice device,
        string? broadcastAddress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sucht best-effort die IPv4-Adresse zu einer MAC-Adresse in <c>/proc/net/arp</c>.
    /// Gibt <c>null</c> zurück, wenn die Tabelle nicht lesbar ist oder kein vollständiger
    /// Eintrag gefunden wird.
    /// </summary>
    Task<string?> FindIpAddressAsync(
        string macAddress,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Durchsucht die Linux-Nachbartabelle nach den angegebenen Dashboard-Geräten.
    /// Zurückgegeben werden nur gefundene Geräte als Kopien mit normalisierter <c>Mac</c>
    /// und erkannter <c>Ip</c>; Name, Icon, Sort, Visible und die übrigen Metadaten bleiben
    /// erhalten. Bei einer nicht lesbaren Tabelle ist das Ergebnis leer.
    /// </summary>
    Task<IReadOnlyList<WolDevice>> ScanAsync(
        IEnumerable<WolDevice> devices,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prüft aktiv, ob ein Gerät aktuell erreichbar ist. Verwendet die gespeicherte IP oder
    /// die aus der Nachbartabelle ermittelte Adresse und einen ICMP-Echo mit kurzem Timeout.
    /// </summary>
    Task<bool> IsReachableAsync(
        WolDevice device,
        CancellationToken cancellationToken = default);

    /// <summary>Sucht alle vollständigen Einträge in der Nachbartabelle.</summary>
    Task<IReadOnlyList<WolDeviceScanResult>> ScanNetworkAsync(
        CancellationToken cancellationToken = default);
}
