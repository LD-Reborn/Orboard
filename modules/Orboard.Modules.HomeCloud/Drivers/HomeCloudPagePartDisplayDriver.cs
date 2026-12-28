using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.DisplayManagement.Views;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Drivers;

public sealed class HomeCloudPagePartDisplayDriver(
    IAntiforgery antiforgery,
    IHttpContextAccessor httpContextAccessor) : ContentPartDisplayDriver<HomeCloudPagePart>
{
    public override IDisplayResult Display(HomeCloudPagePart part, BuildPartDisplayContext context)
    {
        var httpContext = httpContextAccessor.HttpContext ??
            throw new InvalidOperationException("Der Display-Kontext benötigt ein HTTP-Kontext.");
        var tokens = antiforgery.GetAndStoreTokens(httpContext);
        return Initialize<HomeCloudPageViewModel>("HomeCloudPagePart", model =>
        {
            model.Part = part;
            model.AntiForgeryToken = tokens.RequestToken ?? "";
        }).Location("Detail", "Content:1000");
    }
}
