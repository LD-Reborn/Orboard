using Microsoft.Extensions.DependencyInjection;
using OrchardCore.Data.Migration;
using OrchardCore.Modules;

namespace Orboard.Modules.HomeCloud;

/// <summary>Sorgt dafür, dass die mitaktivierten CMS-Features auch ihre eigenen Migrationen erhalten.</summary>
public sealed class CmsMigrationRunner(IServiceProvider serviceProvider) : ModularTenantEvents
{
    private static readonly string[] CmsFeatureIds =
    [
        "OrchardCore.Contents",
        "OrchardCore.ContentTypes",
        "OrchardCore.Widgets",
        "OrchardCore.Flows",
        "OrchardCore.Autoroute",
        "OrchardCore.Title",
        "OrchardCore.Markdown",
        "OrchardCore.ContentPreview",
        "Orboard.Modules.HomeCloud",
    ];

    public override async Task ActivatingAsync()
    {
        var migrationManager = serviceProvider.GetRequiredService<IDataMigrationManager>();
        await migrationManager.UpdateAsync(CmsFeatureIds);
    }
}
