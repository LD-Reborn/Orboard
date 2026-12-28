using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.DisplayManagement.Views;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Drivers;

/// <summary>Editor für Höhe und Sichtbarkeit einer HomeCloud-Spalte.</summary>
public sealed class HomeCloudColumnPartDisplayDriver : ContentPartDisplayDriver<HomeCloudColumnPart>
{
    public override Task<IDisplayResult> EditAsync(
        HomeCloudColumnPart part, BuildPartEditorContext context) =>
        Task.FromResult<IDisplayResult>(Initialize<HomeCloudColumnEditViewModel>("HomeCloudColumnPart_Edit", model =>
        {
            model.Height = part.Height;
            model.Visible = !part.Hidden;
        }).Location("Content"));

    public override async Task<IDisplayResult> UpdateAsync(
        HomeCloudColumnPart part, UpdatePartEditorContext context)
    {
        var model = new HomeCloudColumnEditViewModel();
        await context.Updater.TryUpdateModelAsync(model, Prefix);
        if (model.Height is < 0 or > 1000)
        {
            context.Updater.ModelState.AddModelError(nameof(model.Height),
                "Die Höhe muss zwischen 0 (automatisch) und 1000 Grid-Zeilen liegen.");
            return await EditAsync(part, context);
        }

        part.Height = model.Height;
        part.Hidden = !model.Visible;
        return await EditAsync(part, context);
    }
}
