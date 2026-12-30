using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.Data.Migration;
using OrchardCore.Modules;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Drivers;
using Orboard.Modules.HomeCloud.CmsMigrations;

namespace Orboard.Modules.HomeCloud;

[RequireFeatures(
    "OrchardCore.Contents",
    "OrchardCore.ContentTypes",
    "OrchardCore.Widgets",
    "OrchardCore.Flows",
    "OrchardCore.Autoroute",
    "OrchardCore.Title",
    "OrchardCore.Markdown",
    "OrchardCore.HomeRoute")]
public sealed class CmsContentStartup : StartupBase
{
    public override void ConfigureServices(IServiceCollection services)
    {
        services.AddDataMigration<CmsContentMigrations>();
        services.AddDataMigration<CmsNoteContentMigrations>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModularTenantEvents, CmsMigrationRunner>());
        services.AddContentPart<HomeCloudPagePart>()
            .AddHandler<HomeCloudPagePartHandler>()
            .UseDisplayDriver<HomeCloudPagePartDisplayDriver>();
        services.AddContentPart<HomeCloudWidgetPart>()
            .UseDisplayDriver<HomeCloudWidgetPartDisplayDriver>();
        services.AddContentPart<HomeCloudColumnPart>()
            .UseDisplayDriver<HomeCloudColumnPartDisplayDriver>();
        services.AddContentPart<HomeCloudNoteFolderPart>()
            .AddHandler<HomeCloudNoteFolderPartHandler>()
            .UseDisplayDriver<HomeCloudNoteFolderPartDisplayDriver>();
    }
}
