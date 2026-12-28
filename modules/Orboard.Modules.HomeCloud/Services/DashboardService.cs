using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Widget-Definitionen, Standardlayout und Layout-Verwaltung.</summary>
public sealed class DashboardService(HomeCloudStore store)
{
    public static IReadOnlyList<WidgetDefinition> Definitions { get; } =
    [
        new() { Type = "links", Title = "Links", W = 6, H = 4 },
        new() { Type = "postit", Title = "Postit", W = 6, H = 4, Config = "{\"folder\":\"Allgemein\"}" },
        new() { Type = "notes", Title = "Notizen", W = 6, H = 4, Config = "{\"folder\":\"Allgemein\"}" },
        new() { Type = "strata", Title = "Strata", W = 6, H = 3, CreateByDefault = false },
        new() { Type = "grafana", Title = "Grafana", W = 6, H = 6, CreateByDefault = false },
        new() { Type = "system", Title = "System", W = 6, H = 3 },
        new() { Type = "weather", Title = "Wetter", W = 6, H = 5, Config = "{\"latitude\":52.52,\"longitude\":13.405,\"location\":\"Berlin\"}" },
        new() { Type = "wol", Title = "Wake on LAN", W = 6, H = 4 },
        new() { Type = "calendar", Title = "Kalender", W = 12, H = 6, Config = "{\"state\":\"\",\"special\":true,\"school\":true}" },
        new() { Type = "files", Title = "Dateien", W = 6, H = 4 },
    ];

    public async Task EnsureDefaultsAsync(HomeCloudUserContext user, CancellationToken cancellationToken = default)
    {
        var known = await store.ListAsync<WidgetDefault>(user.Id, HomeCloudKinds.WidgetDefault, cancellationToken);
        var knownTypes = known.Select(item => item.Type).ToHashSet(StringComparer.Ordinal);
        var instances = await store.ListAsync<WidgetInstance>(user.Id, HomeCloudKinds.Widget, cancellationToken);

        foreach (var definition in Definitions)
        {
            if (!definition.CreateByDefault)
            {
                continue;
            }
            if (knownTypes.Contains(definition.Type))
            {
                continue;
            }

            await store.SaveAsync(new WidgetDefault { Type = definition.Type }, user.Id, user.Name,
                HomeCloudKinds.WidgetDefault, definition.Type, cancellationToken);
            var (x, y) = FreeSpot(instances, definition.W, definition.H);
            var instance = new WidgetInstance
            {
                Type = definition.Type,
                X = x,
                Y = y,
                W = definition.W,
                H = definition.H,
                Config = definition.Config,
            };
            await store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget, cancellationToken: cancellationToken);
            instances = instances.Concat([instance]).ToList();
        }
    }

    public static WidgetDefinition? Definition(string type) =>
        Definitions.FirstOrDefault(definition => definition.Type == type);

    public static (int X, int Y) FreeSpot(IEnumerable<WidgetInstance> existing, int width, int height)
    {
        var items = existing.ToList();
        width = Math.Clamp(width, 1, 12);
        height = Math.Max(1, height);
        for (var y = 0;; y++)
        {
            for (var x = 0; x + width <= 12; x++)
            {
                var free = items.All(item =>
                    x >= item.X + item.W || item.X >= x + width ||
                    y >= item.Y + item.H || item.Y >= y + height);
                if (free)
                {
                    return (x, y);
                }
            }
        }
    }
}
