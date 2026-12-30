using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.DisplayManagement.Views;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Drivers;

public sealed class HomeCloudPagePartDisplayDriver(
    IAntiforgery antiforgery,
    IHttpContextAccessor httpContextAccessor,
    PageTreeService pageTree) : ContentPartDisplayDriver<HomeCloudPagePart>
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

    public override async Task<IDisplayResult> UpdateAsync(
        HomeCloudPagePart part, UpdatePartEditorContext context)
    {
        await context.Updater.TryUpdateModelAsync(part, Prefix);
        return await EditAsync(part, context);
    }

    public override async Task<IDisplayResult> EditAsync(
        HomeCloudPagePart part, BuildPartEditorContext context)
    {
        var httpContext = httpContextAccessor.HttpContext ??
            throw new InvalidOperationException("Der Editor-Kontext benötigt ein HTTP-Kontext.");
        var user = httpContext.User;
        var items = await pageTree.GetAdminTreeAsync(user, cancellationToken: httpContext.RequestAborted);
        return Initialize<HomeCloudPageEditViewModel>("HomeCloudPagePart_Edit", model =>
        {
            model.Part = part;
            model.ContentItemId = part.ContentItem.ContentItemId;
            model.Position = part.Position;
            model.IsFolder = part.IsFolder;
            model.Tree = new PageTreePickerModel
            {
                Items = items,
                SelectedParentId = part.ParentContentItemId,
                ExcludedContentItemId = null,
            };
        }).Location("Detail", "Content");
    }
}
