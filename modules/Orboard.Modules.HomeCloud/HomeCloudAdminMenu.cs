using Microsoft.Extensions.Localization;
using OrchardCore.Navigation;

namespace Orboard.Modules.HomeCloud;

/// <summary>Fügt den Seiten-Baum unter dem Orchard-Adminmenü „Inhalt“ hinzu.</summary>
public sealed class HomeCloudAdminMenu : AdminNavigationProvider
{
    private readonly IStringLocalizer S;

    public HomeCloudAdminMenu(IStringLocalizer<HomeCloudAdminMenu> localizer)
    {
        S = localizer;
    }

    protected override async ValueTask BuildAsync(NavigationBuilder builder)
    {
        await builder.AddAsync(S["Content"], NavigationConstants.AdminMenuContentPosition, async content =>
        {
            content.AddClass("content").Id("content");
            await content.AddAsync(S["Seiten"], "after", async pages =>
            {
                pages.Action("Index", "CmsPageTreeAdmin", new { area = "Orboard.Modules.HomeCloud" });
                pages.LocalNav();
                await Task.CompletedTask;
            });
        }, priority: 1);
    }
}
