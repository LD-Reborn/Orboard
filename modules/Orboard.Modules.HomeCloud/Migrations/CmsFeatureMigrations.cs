using OrchardCore.Data.Migration;
using OrchardCore.Environment.Shell;

namespace Orboard.Modules.HomeCloud.CmsMigrations;

/// <summary>
/// Aktiviert die CMS-Features in einem ersten Shell-Durchlauf. Die eigentliche
/// Content-Migration wird erst nach dem Neuaufbau des Shells registriert.
/// </summary>
public sealed class CmsFeatureMigrations(IShellFeaturesManager features) : DataMigration
{
    private static readonly string[] RequiredFeatureIds =
    [
        "OrchardCore.Contents",
        "OrchardCore.ContentTypes",
        "OrchardCore.Widgets",
        "OrchardCore.Flows",
        "OrchardCore.Autoroute",
        "OrchardCore.Title",
        "OrchardCore.Markdown",
        "OrchardCore.HomeRoute",
        "OrchardCore.ContentPreview",
    ];

    public async Task<int> CreateAsync()
    {
        await EnableMissingFeaturesAsync();
        return 3;
    }

    public async Task<int> UpdateFrom1Async()
    {
        await EnableMissingFeaturesAsync();
        return 3;
    }

    public async Task<int> UpdateFrom2Async()
    {
        await EnableMissingFeaturesAsync();
        return 3;
    }

    private async Task EnableMissingFeaturesAsync()
    {
        var enabled = await features.GetEnabledFeaturesAsync();
        var enabledIds = enabled.Select(feature => feature.Id).ToHashSet(StringComparer.Ordinal);
        var missing = RequiredFeatureIds.Where(id => !enabledIds.Contains(id)).ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        var available = await features.GetAvailableFeaturesAsync();
        var toEnable = available.Where(feature => missing.Contains(feature.Id)).ToArray();
        await features.EnableFeaturesAsync(toEnable, force: true);
    }
}
