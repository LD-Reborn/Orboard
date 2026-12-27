using System.Security.Claims;

namespace Orboard.Modules.HomeCloud.Services;

public sealed record HomeCloudUserContext(string Id, string Name);

public static class HomeCloudUser
{
    public static HomeCloudUserContext Current(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true)
        {
            throw new InvalidOperationException("Kein OrchardCore-Benutzer angemeldet.");
        }

        // Die stabile OrchardCore-Benutzer-ID ist die EigenesDaten-Grenze.
        // Ein Benutzername darf weder als Ersatz dienen noch beim Wechsel
        // das Zugriffsrecht auf fremde Daten verändern.
        var id = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var name = principal.Identity.Name ?? principal.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("Der OrchardCore-Benutzer besitzt keine vollständige Identität.");
        }

        return new HomeCloudUserContext(id, name);
    }
}
