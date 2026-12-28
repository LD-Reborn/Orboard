using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.ContentPreview;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using OrchardCore.DisplayManagement.Views;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Controllers;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Drivers;

public sealed class HomeCloudWidgetPartDisplayDriver(
    WidgetRenderer renderer,
    HomeCloudStore store,
    IHttpContextAccessor httpContextAccessor,
    IAntiforgery antiforgery,
    IWakeOnLanService wakeOnLan) : ContentPartDisplayDriver<HomeCloudWidgetPart>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public override async Task<IDisplayResult> DisplayAsync(
        HomeCloudWidgetPart part, BuildPartDisplayContext context)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return null!;
        }

        var user = HomeCloudUser.Current(httpContext.User);
        var legacyType = CmsContentMigrations.LegacyTypeFor(part.ContentItem.ContentType);
        var instance = await store.GetAsync<WidgetInstance>(
            part.LegacyWidgetId, user.Id, HomeCloudKinds.Widget, httpContext.RequestAborted);
        instance ??= new WidgetInstance
        {
            Id = part.LegacyWidgetId,
            Type = legacyType,
            Config = part.Config,
            W = 12,
            H = part.Height,
        };
        instance.Type = legacyType;
        instance.Config = part.Config;

        var widget = await renderer.RenderAsync(instance, user,
            edit: instance.Type is "notes" or "postit", httpContext.RequestAborted);
        if (part.ContentItem.TryGet<TitlePart>(out var titlePart) && !string.IsNullOrWhiteSpace(titlePart.Title))
        {
            widget.Title = titlePart.Title;
        }
        else
        {
            widget.Title = part.ContentItem.DisplayText;
        }

        var size = part.ContentItem.TryGet<FlowMetadata>(out var flowMetadata) ? flowMetadata.Size : 100;
        return Initialize<HomeCloudWidgetViewModel>("HomeCloudWidget", model =>
        {
            model.Part = part;
            model.Widget = widget;
            model.WidthColumns = HomeCloudWidgetViewModel.ColumnsForSize(size);
            model.Height = part.Height > 0 ? part.Height : 4;
        }).Location("Detail", "Content");
    }

    public override IDisplayResult Edit(HomeCloudWidgetPart part, BuildPartEditorContext context)
    {
        var legacyType = CmsContentMigrations.LegacyTypeFor(part.ContentItem.ContentType);
        var httpContext = httpContextAccessor.HttpContext;
        var antiForgeryToken = httpContext is null
            ? ""
            : antiforgery.GetAndStoreTokens(httpContext).RequestToken ?? "";
        return Initialize<HomeCloudWidgetEditViewModel>("HomeCloudWidgetPart_Edit", model =>
        {
            model.ContentItemId = part.ContentItem.ContentItemId;
            model.LegacyWidgetId = part.LegacyWidgetId;
            model.LegacyType = legacyType;
            model.Config = part.Config;
            model.AntiForgeryToken = antiForgeryToken;
            model.Height = part.Height;

            if (legacyType == "weather")
            {
                try
                {
                    var config = JsonSerializer.Deserialize<WeatherConfig>(part.Config, JsonOptions);
                    if (config is not null)
                    {
                        model.Latitude = config.Latitude;
                        model.Longitude = config.Longitude;
                        model.Location = config.Location;
                    }
                }
                catch (JsonException)
                {
                    model.Error = "Die gespeicherte Wetterkonfiguration ist ungültig.";
                }
            }
            else if (legacyType == "calendar")
            {
                var settings = CalendarWidgetService.ReadSettings(part.Config);
                model.State = settings.State;
                model.Special = settings.Special;
                model.School = settings.School;
                model.States = CalendarWidgetService.States();
            }
            else if (legacyType is "notes" or "postit")
            {
                model.Folder = NoteWidgetSettings.ReadFolder(part.Config);
            }
        });
    }

    public override async Task<IDisplayResult> UpdateAsync(
        HomeCloudWidgetPart part, UpdatePartEditorContext context)
    {
        var model = new HomeCloudWidgetEditViewModel();
        await context.Updater.TryUpdateModelAsync(model, Prefix);

        // Live preview creates transient nested content items. Recover the legacy
        // ID from the editor form instead of creating a new legacy widget.
        if (part.LegacyWidgetId <= 0 && model.LegacyWidgetId > 0)
        {
            part.LegacyWidgetId = model.LegacyWidgetId;
        }

        var legacyType = CmsContentMigrations.LegacyTypeFor(part.ContentItem.ContentType);
        var httpContext = httpContextAccessor.HttpContext;
        var isPreview = httpContext?.Features.Get<ContentPreviewFeature>()?.Previewing == true;
        List<LinkInput>? linkInputs = null;
        if (legacyType == "links" && httpContext is not null && !isPreview &&
            !string.IsNullOrWhiteSpace(model.LinksJson))
        {
            linkInputs = await ReadLinksAsync(part, model.LinksJson, httpContext, context);
            if (linkInputs is null)
            {
                return Edit(part, context);
            }
        }

        string config;
        if (legacyType == "weather")
        {
            if (model.Latitude is not { } latitude || !IsCoordinate(latitude, -90, 90) ||
                model.Longitude is not { } longitude || !IsCoordinate(longitude, -180, 180))
            {
                context.Updater.ModelState.AddModelError(string.Empty, "Breiten- und Längengrad müssen gültige Koordinaten sein.");
                return Edit(part, context);
            }

            var location = model.Location?.Trim() ?? "";
            if (location.Length > 200)
            {
                context.Updater.ModelState.AddModelError(nameof(model.Location), "Der Ortsname darf höchstens 200 Zeichen lang sein.");
                return Edit(part, context);
            }

            config = JsonSerializer.Serialize(new WeatherConfig
            {
                Latitude = latitude,
                Longitude = longitude,
                Location = location,
            }, JsonOptions);
        }
        else if (legacyType == "calendar")
        {
            config = JsonSerializer.Serialize(new
            {
                state = model.State ?? "",
                special = model.Special,
                school = model.School,
            }, JsonOptions);
        }
        else if (legacyType is "notes" or "postit")
        {
            string folder;
            try
            {
                folder = NoteWidgetSettings.NormalizeFolder(model.Folder);
            }
            catch (ArgumentException exception)
            {
                context.Updater.ModelState.AddModelError(nameof(model.Folder), exception.Message);
                return Edit(part, context);
            }
            config = NoteWidgetSettings.FolderConfig(folder);
            if (httpContext is not null && !isPreview)
            {
                var user = HomeCloudUser.Current(httpContext.User);
                await NoteFolderService.EnsureAsync(store, user.Id, user.Name, folder,
                    httpContext.RequestAborted);
            }
        }
        else
        {
            config = "{}";
        }

        if (model.Height < 1)
        {
            context.Updater.ModelState.AddModelError(nameof(model.Height), "Die Höhe muss mindestens 1 sein.");
            return Edit(part, context);
        }

        part.Config = config;
        part.Height = model.Height;

        if (httpContext is not null && !isPreview)
        {
            var user = HomeCloudUser.Current(httpContext.User);
            var instance = part.LegacyWidgetId > 0
                ? await store.GetAsync<WidgetInstance>(part.LegacyWidgetId, user.Id, HomeCloudKinds.Widget,
                    httpContext.RequestAborted)
                : null;

            if (instance is null)
            {
                var definition = DashboardService.Definition(legacyType);
                var existing = await store.ListAsync<WidgetInstance>(user.Id, HomeCloudKinds.Widget,
                    httpContext.RequestAborted);
                var (x, y) = DashboardService.FreeSpot(existing, definition?.W ?? 12, definition?.H ?? part.Height);
                instance = new WidgetInstance
                {
                    Type = legacyType,
                    X = x,
                    Y = y,
                    W = definition?.W ?? 12,
                    H = part.Height,
                    Config = config,
                };
                await store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget,
                    cancellationToken: httpContext.RequestAborted);
                part.LegacyWidgetId = instance.Id;
            }
            else
            {
                instance.Type = legacyType;
                instance.Config = config;
                instance.H = part.Height;
                await store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget,
                    cancellationToken: httpContext.RequestAborted);
            }
        }

        if (legacyType == "wol" && httpContext is not null && !isPreview &&
            !string.IsNullOrWhiteSpace(model.WolDevicesJson))
        {
            if (!await SynchronizeWolDevicesAsync(part, model.WolDevicesJson, httpContext, context))
            {
                return Edit(part, context);
            }
        }

        if (linkInputs is not null && httpContext is not null)
        {
            if (!await SynchronizeLinksAsync(part, linkInputs, httpContext, context))
            {
                return Edit(part, context);
            }
        }

        return Edit(part, context);
    }

    private async Task<bool> SynchronizeWolDevicesAsync(
        HomeCloudWidgetPart part, string json, HttpContext httpContext, UpdatePartEditorContext context)
    {
        List<WolDeviceInput>? inputs;
        try
        {
            inputs = JsonSerializer.Deserialize<List<WolDeviceInput>>(json, JsonOptions);
        }
        catch (JsonException)
        {
            context.Updater.ModelState.AddModelError(
                nameof(HomeCloudWidgetEditViewModel.WolDevicesJson),
                "Die Wake-on-LAN-Gerätedaten sind ungültig.");
            return false;
        }

        if (inputs is null)
        {
            return true;
        }

        var user = HomeCloudUser.Current(httpContext.User);
        var devices = (await store.ListAsync<WolDevice>(
                user.Id, HomeCloudKinds.WolDevice, httpContext.RequestAborted))
            .Where(device => device.InstanceId == part.LegacyWidgetId)
            .ToList();
        var devicesById = devices.ToDictionary(device => device.Id);
        var updatedIds = new HashSet<long>();

        foreach (var input in inputs)
        {
            if (!TryValidateWolDeviceInput(input, out var name, out var mac, out var ip, out var icon, out var error))
            {
                context.Updater.ModelState.AddModelError(string.Empty, error ?? "Ungültige Wake-on-LAN-Gerätedaten.");
                return false;
            }

            if (input.Id > 0)
            {
                if (!devicesById.TryGetValue(input.Id, out var device) || updatedIds.Contains(input.Id))
                {
                    context.Updater.ModelState.AddModelError(string.Empty, "Ein Wake-on-LAN-Gerät wurde nicht gefunden.");
                    return false;
                }
                if (devices.Any(item => item.Id != input.Id && string.Equals(item.Mac, mac, StringComparison.OrdinalIgnoreCase)))
                {
                    context.Updater.ModelState.AddModelError(string.Empty, "Ein anderes Gerät hat schon diese MAC-Adresse.");
                    return false;
                }

                device.Name = name;
                device.Mac = mac;
                device.Ip = ip;
                device.Icon = icon;
                device.Visible = true;
                await store.SaveAsync(device, user.Id, user.Name, HomeCloudKinds.WolDevice,
                    cancellationToken: httpContext.RequestAborted);
                updatedIds.Add(input.Id);
                continue;
            }

            if (devices.Any(item => string.Equals(item.Mac, mac, StringComparison.OrdinalIgnoreCase)))
            {
                context.Updater.ModelState.AddModelError(string.Empty, "Ein Gerät mit dieser MAC-Adresse ist schon in der Liste.");
                return false;
            }

            var newDevice = new WolDevice
            {
                InstanceId = part.LegacyWidgetId,
                Name = name,
                Mac = mac,
                Ip = ip,
                Icon = icon,
                Visible = true,
                Sort = devices.Count,
            };
            await store.SaveAsync(newDevice, user.Id, user.Name, HomeCloudKinds.WolDevice,
                cancellationToken: httpContext.RequestAborted);
            devices.Add(newDevice);
            devicesById[newDevice.Id] = newDevice;
        }
        return true;
    }

    private async Task<List<LinkInput>?> ReadLinksAsync(
        HomeCloudWidgetPart part, string json, HttpContext httpContext,
        UpdatePartEditorContext context)
    {
        List<LinkInput>? inputs;
        try
        {
            inputs = JsonSerializer.Deserialize<List<LinkInput>>(json, JsonOptions);
        }
        catch (JsonException)
        {
            context.Updater.ModelState.AddModelError(
                nameof(HomeCloudWidgetEditViewModel.LinksJson), "Die Linkdaten sind ungültig.");
            return null;
        }

        if (inputs is null)
        {
            context.Updater.ModelState.AddModelError(
                nameof(HomeCloudWidgetEditViewModel.LinksJson), "Die Linkdaten sind ungültig.");
            return null;
        }

        var user = HomeCloudUser.Current(httpContext.User);
        var existing = (await store.ListAsync<LinkItem>(
                user.Id, HomeCloudKinds.Link, httpContext.RequestAborted))
            .Where(link => link.InstanceId == part.LegacyWidgetId)
            .ToList();
        var existingById = existing.ToDictionary(link => link.Id);
        var seen = new HashSet<long>();

        foreach (var input in inputs)
        {
            if (!TryValidateLinkInput(input, out var name, out var url, out var icon, out var error))
            {
                context.Updater.ModelState.AddModelError(
                    nameof(HomeCloudWidgetEditViewModel.LinksJson), error ?? "Ungültige Linkdaten.");
                return null;
            }
            if (input.Id < 0 || (input.Id > 0 &&
                (!existingById.ContainsKey(input.Id) || !seen.Add(input.Id))))
            {
                context.Updater.ModelState.AddModelError(
                    nameof(HomeCloudWidgetEditViewModel.LinksJson),
                    "Ein Link wurde nicht gefunden oder wurde doppelt gesendet.");
                return null;
            }

            input.Name = name;
            input.Url = url;
            input.Icon = icon;
        }
        return inputs;
    }

    private bool TryValidateLinkInput(
        LinkInput? input, out string name, out string url, out string icon, out string? error)
    {
        name = input?.Name?.Trim() ?? "";
        url = input?.Url?.Trim() ?? "";
        icon = input?.Icon?.Trim() ?? "";
        error = null;

        if (name.Length == 0)
        {
            name = url;
        }
        if (name.Length == 0)
        {
            error = "Bitte einen Namen oder eine Adresse angeben.";
            return false;
        }
        if (url.Length == 0)
        {
            error = "Bitte eine Adresse angeben.";
            return false;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "Die Adresse muss mit http:// oder https:// beginnen.";
            return false;
        }
        if (LinkIcon.IsImage(icon) && !LinkIcon.IsValidImage(icon))
        {
            error = "Das Bildsymbol ist ungültig.";
            return false;
        }
        if (LinkIcon.IsPack(icon) && !LinkIcon.IsValidPack(icon))
        {
            error = "Das Icon-Pack-Symbol ist ungültig.";
            return false;
        }
        if (LinkIcon.IsFontAwesome(icon) && !LinkIcon.IsValidFontAwesome(icon))
        {
            error = "Das FontAwesome-Symbol ist ungültig.";
            return false;
        }
        if (LinkIcon.IsTabler(icon) && !LinkIcon.IsValidTabler(icon))
        {
            error = "Das Tabler-Symbol ist ungültig.";
            return false;
        }
        return true;
    }

    private async Task<bool> SynchronizeLinksAsync(
        HomeCloudWidgetPart part, List<LinkInput> inputs, HttpContext httpContext,
        UpdatePartEditorContext context)
    {
        if (part.LegacyWidgetId <= 0)
        {
            context.Updater.ModelState.AddModelError(
                nameof(HomeCloudWidgetEditViewModel.LinksJson),
                "Das Link-Widget muss zuerst gespeichert werden.");
            return false;
        }

        var user = HomeCloudUser.Current(httpContext.User);
        var existing = (await store.ListAsync<LinkItem>(
                user.Id, HomeCloudKinds.Link, httpContext.RequestAborted))
            .Where(link => link.InstanceId == part.LegacyWidgetId)
            .ToList();
        var existingById = existing.ToDictionary(link => link.Id);
        var kept = new HashSet<long>();

        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            if (input.Id > 0)
            {
                if (!existingById.TryGetValue(input.Id, out var link) || !kept.Add(input.Id))
                {
                    context.Updater.ModelState.AddModelError(
                        nameof(HomeCloudWidgetEditViewModel.LinksJson),
                        "Ein Link wurde nicht gefunden oder wurde doppelt gesendet.");
                    return false;
                }
                link.Name = input.Name;
                link.Url = input.Url;
                link.Icon = input.Icon;
                link.CheckStatus = input.CheckStatus;
                link.Sort = index;
                await store.SaveAsync(link, user.Id, user.Name, HomeCloudKinds.Link,
                    cancellationToken: httpContext.RequestAborted);
            }
            else
            {
                var link = new LinkItem
                {
                    InstanceId = part.LegacyWidgetId,
                    Name = input.Name,
                    Url = input.Url,
                    Icon = input.Icon,
                    CheckStatus = input.CheckStatus,
                    Sort = index,
                };
                await store.SaveAsync(link, user.Id, user.Name, HomeCloudKinds.Link,
                    cancellationToken: httpContext.RequestAborted);
            }
        }

        foreach (var link in existing.Where(item => !kept.Contains(item.Id)))
        {
            await store.DeleteAsync(link.Id, user.Id, HomeCloudKinds.Link,
                httpContext.RequestAborted);
        }
        return true;
    }

    private bool TryValidateWolDeviceInput(
        WolDeviceInput? input, out string name, out string mac, out string ip, out string icon, out string? error)
    {
        name = input?.Name?.Trim() ?? "";
        ip = input?.Ip?.Trim() ?? "";
        icon = input?.Icon?.Trim() ?? "";
        mac = "";
        error = null;

        if (name.Length == 0)
        {
            name = ip;
        }
        if (name.Length is 0 or > 100)
        {
            error = "Bitte einen Namen oder eine IP-Adresse angeben.";
            return false;
        }
        if (!wakeOnLan.TryNormalizeMacAddress(input?.Mac, out mac))
        {
            error = "Bitte eine gültige MAC-Adresse eingeben.";
            return false;
        }
        if (ip.Length > 0 && (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork))
        {
            error = "Die IP-Adresse muss eine gültige IPv4-Adresse sein.";
            return false;
        }
        if (icon.Length > 50)
        {
            error = "Das Symbol darf höchstens 50 Zeichen lang sein.";
            return false;
        }
        return true;
    }

    private static bool IsCoordinate(double value, double minimum, double maximum) =>
        double.IsFinite(value) && value >= minimum && value <= maximum;
}
