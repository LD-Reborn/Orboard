using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OrchardCore.Data;
using OrchardCore.Data.Migration;
using OrchardCore.Modules;
using OrchardCore.Navigation;
using OrchardCore.Security.Permissions;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Services;
using Orboard.Modules.HomeCloud.Routing;

namespace Orboard.Modules.HomeCloud;

public sealed class Startup : OrchardCore.Modules.StartupBase
{
    public override void ConfigureServices(IServiceCollection services)
    {
        services.AddPermissionProvider<HomeCloudPermissionProvider>();
        services.AddNavigationProvider<HomeCloudAdminMenu>();
        services.AddScoped<HomeCloudStore>();
        services.AddScoped<DashboardService>();
        services.AddScoped<WidgetRenderer>();
        services.AddScoped<HomeCloudPageRenderer>();
        services.AddTransient<HomeCloudAutorouteTransformer>();
        services.AddScoped<InternalLinkService>();
        services.AddScoped<PageTreeService>();
        services.AddScoped<NoteContentService>();
        services.AddScoped<PostitContentService>();
        services.AddScoped<CmsNoteContentService>();
        services.AddScoped<OrchardAccountService>();
        services.AddSingleton<MarkdownService>();
        services.AddSingleton<WeatherGeocodingService>();
        services.AddHttpClient("HomeCloudWeather", client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddTransient<IWeatherService>(provider => new WeatherService(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("HomeCloudWeather")));
        services.AddHttpClient("HomeCloudLinks", client => client.Timeout = TimeSpan.FromSeconds(3))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
            });
        services.AddHttpClient("HomeCloudLinkFavicons", client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
            });
        services.AddSingleton<LinkFaviconService>();
        services.AddHttpClient("StrataMetrics", client => client.Timeout = TimeSpan.FromSeconds(3));
        services.AddScoped<StrataWidgetService>();
        services.AddHttpClient("HomeCloudKnowledgeBase", client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<KnowledgeBaseSecurityService>();
        services.AddScoped<KnowledgeBaseMcpClient>();
        services.AddScoped<KnowledgeBaseSyncService>();
        services.AddScoped<KnowledgeBaseSyncOutboxService>();
        services.AddHttpClient("HomeCloudSchoolHolidays", client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<ISchoolHolidayService>(provider => new SchoolHolidayService(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("HomeCloudSchoolHolidays")));
        services.AddSingleton<IWakeOnLanService, WakeOnLanService>();
        services.AddOptions<HomeCloudFileOptions>().BindConfiguration("HomeCloud:Files");
        services.AddSingleton<IFileService>(provider =>
            new FileService(provider.GetRequiredService<IOptions<HomeCloudFileOptions>>().Value));
        services.AddOptions<HomeCloudSystemOptions>().BindConfiguration("HomeCloud:System");
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<HomeCloudSystemOptions>>().Value;
            var environment = provider.GetRequiredService<IHostEnvironment>();
            var dataPath = Path.GetFullPath(options.DataPath, environment.ContentRootPath);
            return new SystemMetricsReader("/", dataPath);
        });
        services.AddSingleton<SystemMetricsService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModularTenantEvents, SystemMetricsSampler>());
        services.AddDataMigration<Migrations>();
        services.AddDataMigration<CmsFeatureMigrations>();
        services.AddDataMigration<CmsWidgetTypeMigrations>();
        services.AddDataMigration<CmsIntegrationWidgetMigrations>();
        services.AddDataMigration<CmsColumnMigrations>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModularTenantEvents, AutomaticDataMigrations>());
        services.AddIndexProvider<HomeCloudRecordIndexProvider>();
        services.AddIndexProvider<HomeCloudPostitIndexProvider>();
        services.AddIndexProvider<HomeCloudCalendarNameIndexProvider>();
        services.AddIndexProvider<HomeCloudCalendarUidIndexProvider>();
    }

    public override void Configure(IApplicationBuilder builder, IEndpointRouteBuilder routes, IServiceProvider serviceProvider)
    {
        routes.MapDynamicControllerRoute<HomeCloudAutorouteTransformer>("/{any}/{**slug}", state: null!, order: -1);
        routes.MapControllers();
        routes.MapAreaControllerRoute(
            name: "Home",
            areaName: "Orboard.Modules.HomeCloud",
            pattern: "Home/Index",
            defaults: new { controller = "Home", action = "Index" }
        );
    }
}
