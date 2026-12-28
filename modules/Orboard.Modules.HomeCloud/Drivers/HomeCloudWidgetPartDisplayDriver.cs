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
    IWakeOnLanService wakeOnLan,
    InternalLinkService internalLinks,
    NoteContentService noteContent) : ContentPartDisplayDriver<HomeCloudWidgetPart>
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
            edit: instance.Type is "notes" or "postit", httpContext.RequestAborted, isCms: true);
        widget.CmsContentItemId = part.ContentItem.ContentItemId;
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

    public override async Task<IDisplayResult> EditAsync(
        HomeCloudWidgetPart part, BuildPartEditorContext context)
    {
        var legacyType = CmsContentMigrations.LegacyTypeFor(part.ContentItem.ContentType);
        var httpContext = httpContextAccessor.HttpContext;
        var antiForgeryToken = httpContext is null
            ? ""
            : antiforgery.GetAndStoreTokens(httpContext).RequestToken ?? "";
        var configuredFolder = NoteWidgetSettings.ReadFolder(part.Config);
        var configuredContentItemId = NoteWidgetSettings.ReadContentItemId(part.Config);
        var hasConfiguredContentItemBinding = NoteWidgetSettings.HasContentItemId(part.Config);
        List<NoteFolderChoice> folderChoices = [];
        var folderSelection = NoteContentService.LegacyFolderPrefix + configuredFolder;
        string? folderBindingError = null;

        if ((legacyType == "notes" || legacyType == "postit") && httpContext is not null)
        {
            var user = HomeCloudUser.Current(httpContext.User);
            folderChoices.AddRange(await noteContent.ListFoldersAsync(user.Id, httpContext.RequestAborted));
            var logicalFolders = await NoteFolderService.ListAsync(store, user.Id, httpContext.RequestAborted);
            folderChoices.AddRange(logicalFolders.Select(folder =>
                new NoteFolderChoice(NoteContentService.LegacyFolderPrefix + folder.Name, folder.Name, IsLegacy: true)));
            var logicalNoteFolders = (await store.ListAsync<Note>(user.Id, HomeCloudKinds.Note,
                    httpContext.RequestAborted))
                .Select(note => note.Folder)
                .Where(folder => !string.IsNullOrWhiteSpace(folder))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            folderChoices.AddRange(logicalNoteFolders.Select(folder =>
                new NoteFolderChoice(NoteContentService.LegacyFolderPrefix + folder, folder, IsLegacy: true)));

            if (hasConfiguredContentItemBinding && configuredContentItemId is null)
            {
                folderSelection = NoteContentService.InvalidFolderSelection;
                folderChoices.Add(new NoteFolderChoice(NoteContentService.InvalidFolderSelection,
                    "Ungültige CMS-Ordnerbindung", IsLegacy: false));
                folderBindingError = "Die gespeicherte CMS-Ordnerbindung ist ungültig. Bitte einen Ordner ausdrücklich auswählen.";
            }
            else if (configuredContentItemId is not null)
            {
                if (folderChoices.Any(choice => choice.Value == configuredContentItemId))
                {
                    folderSelection = configuredContentItemId;
                }
                else
                {
                    // Ungültige Bindungen sichtbar und unverändert halten. Ein
                    // unabhängiges Speichern darf die CMS-ID nicht still entfernen.
                    folderSelection = configuredContentItemId;
                    folderChoices.Add(new NoteFolderChoice(configuredContentItemId,
                        $"{configuredFolder} (Orchard-Ordner nicht verfügbar)", IsLegacy: false));
                    folderBindingError = "Der konfigurierte Orchard-Ordner ist nicht verfügbar oder die Berechtigung fehlt. Bitte einen anderen Ordner ausdrücklich wählen.";
                }
            }
            else if (!folderChoices.Any(choice => choice.Value == folderSelection))
            {
                // Auch ein nicht mehr vorhandener logischer Ordner bleibt auswählbar,
                // damit ein Speichern seine YesSql-Daten nicht verwirft.
                folderChoices.Add(new NoteFolderChoice(folderSelection, configuredFolder, IsLegacy: true));
            }
            folderChoices = folderChoices
                .GroupBy(choice => choice.Value, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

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
            else if (legacyType == "grafana")
            {
                model.GrafanaUrl = GrafanaWidgetSettings.ReadUrl(part.Config);
                model.GrafanaBorderless = GrafanaWidgetSettings.ReadBorderless(part.Config);
            }
            else if (legacyType is "notes" or "postit")
            {
                model.Folder = configuredFolder;
                if (legacyType == "notes" || legacyType == "postit")
                {
                    model.FolderSelection = folderSelection;
                    model.FolderChoices = folderChoices;
                    model.FolderBindingError = folderBindingError;
                }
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
                return await EditAsync(part, context);
            }
        }

        string config;
        if (legacyType == "weather")
        {
            if (model.Latitude is not { } latitude || !IsCoordinate(latitude, -90, 90) ||
                model.Longitude is not { } longitude || !IsCoordinate(longitude, -180, 180))
            {
                context.Updater.ModelState.AddModelError(string.Empty, "Breiten- und Längengrad müssen gültige Koordinaten sein.");
                return await EditAsync(part, context);
            }

            var location = model.Location?.Trim() ?? "";
            if (location.Length > 200)
            {
                context.Updater.ModelState.AddModelError(nameof(model.Location), "Der Ortsname darf höchstens 200 Zeichen lang sein.");
                return await EditAsync(part, context);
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
        else if (legacyType == "grafana")
        {
            try
            {
                config = JsonSerializer.Serialize(new
                {
                    url = GrafanaWidgetSettings.NormalizeUrl(model.GrafanaUrl),
                    borderless = model.GrafanaBorderless,
                }, JsonOptions);
            }
            catch (ArgumentException exception)
            {
                context.Updater.ModelState.AddModelError(nameof(model.GrafanaUrl), exception.Message);
                return await EditAsync(part, context);
            }
        }
        else if (legacyType == "notes" || legacyType == "postit")
        {
            string folder;
            string? contentItemId = null;
            var selection = model.FolderSelection?.Trim() ?? "";
            var configuredContentItemId = NoteWidgetSettings.ReadContentItemId(part.Config);
            var hasConfiguredContentItemBinding = NoteWidgetSettings.HasContentItemId(part.Config);
            var legacyFolder = NoteWidgetSettings.ReadLegacyFolder(part.Config);
            if (!hasConfiguredContentItemBinding && selection != NoteContentService.InvalidFolderSelection)
            {
                legacyFolder ??= NoteWidgetSettings.ReadFolder(part.Config);
            }
            var errorField = selection == NoteContentService.NewFolderSelection
                ? nameof(model.NewFolderName)
                : nameof(model.FolderSelection);
            try
            {
                if (selection == NoteContentService.InvalidFolderSelection)
                {
                    throw new ArgumentException(
                        "Die gespeicherte CMS-Ordnerbindung ist ungültig. Bitte einen Ordner ausdrücklich auswählen.",
                        nameof(model.FolderSelection));
                }
                if (selection == NoteContentService.NewFolderSelection)
                {
                    if (string.IsNullOrWhiteSpace(model.NewFolderName))
                    {
                        throw new ArgumentException("Bitte einen Namen für den neuen Ordner eingeben.",
                            nameof(model.NewFolderName));
                    }
                    folder = NoteWidgetSettings.NormalizeFolder(model.NewFolderName);
                    if (httpContext is not null && !isPreview)
                    {
                        var user = HomeCloudUser.Current(httpContext.User);
                        var created = await noteContent.CreateFolderAsync(folder, user.Id,
                            httpContext.RequestAborted);
                        folder = created.Name;
                        contentItemId = created.Value;
                    }
                }
                else if (selection.StartsWith(NoteContentService.LegacyFolderPrefix, StringComparison.Ordinal))
                {
                    folder = NoteWidgetSettings.NormalizeFolder(
                        selection[NoteContentService.LegacyFolderPrefix.Length..]);
                    if (httpContext is not null && !isPreview)
                    {
                        var user = HomeCloudUser.Current(httpContext.User);
                        await NoteFolderService.EnsureAsync(store, user.Id, user.Name, folder,
                            httpContext.RequestAborted);
                    }
                }
                else if (selection.Length > 0)
                {
                    if (httpContext is null)
                    {
                        // Preview ohne HTTP-Kontext: die Auswahl nicht verwerfen.
                        folder = selection == configuredContentItemId
                            ? NoteWidgetSettings.ReadFolder(part.Config)
                            : model.Folder;
                        contentItemId = selection;
                    }
                    else
                    {
                        var user = HomeCloudUser.Current(httpContext.User);
                        var selected = await noteContent.GetOwnedFolderAsync(selection, user.Id,
                            httpContext.RequestAborted);
                        if (selected is null)
                        {
                            // Die gespeicherte ungültige ID bleibt in part.Config;
                            // der Editor zeigt sie mit Fehler statt sie still zu ersetzen.
                            throw new ArgumentException(
                                "Der ausgewählte Notizen-Ordner ist nicht verfügbar oder die Berechtigung fehlt.",
                                nameof(model.FolderSelection));
                        }
                        folder = NoteContentService.GetFolderName(selected);
                        contentItemId = selected.ContentItemId;
                    }
                }
                else if (configuredContentItemId is not null)
                {
                    // Ältere Formulare ohne FolderSelection dürfen die CMS-Bindung nicht verlieren.
                    if (httpContext is null)
                    {
                        folder = NoteWidgetSettings.ReadFolder(part.Config);
                        contentItemId = configuredContentItemId;
                    }
                    else
                    {
                        var user = HomeCloudUser.Current(httpContext.User);
                        var selected = await noteContent.GetOwnedFolderAsync(configuredContentItemId, user.Id,
                            httpContext.RequestAborted);
                        if (selected is null)
                        {
                            throw new ArgumentException(
                                "Der gespeicherte Notizen-Ordner ist nicht verfügbar oder die Berechtigung fehlt.",
                                nameof(model.FolderSelection));
                        }
                        folder = NoteContentService.GetFolderName(selected);
                        contentItemId = selected.ContentItemId;
                    }
                }
                else
                {
                    // Fallback für ältere Formulare ohne FolderSelection und ohne CMS-Bindung.
                    folder = NoteWidgetSettings.NormalizeFolder(model.Folder);
                    if (httpContext is not null && !isPreview)
                    {
                        var user = HomeCloudUser.Current(httpContext.User);
                        await NoteFolderService.EnsureAsync(store, user.Id, user.Name, folder,
                            httpContext.RequestAborted);
                    }
                }
                config = NoteWidgetSettings.FolderConfig(folder, contentItemId, legacyFolder);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                context.Updater.ModelState.AddModelError(errorField, exception.Message);
                return await EditAsync(part, context);
            }
        }
        else
        {
            config = "{}";
        }

        if (model.Height < 1)
        {
            context.Updater.ModelState.AddModelError(nameof(model.Height), "Die Höhe muss mindestens 1 sein.");
            return await EditAsync(part, context);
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
                return await EditAsync(part, context);
            }
        }

        if (linkInputs is not null && httpContext is not null)
        {
            if (!await SynchronizeLinksAsync(part, linkInputs, httpContext, context))
            {
                return await EditAsync(part, context);
            }
        }

        return await EditAsync(part, context);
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

            if (string.Equals(input.LinkType, "internal", StringComparison.OrdinalIgnoreCase))
            {
                var target = await internalLinks.ResolveAsync(input.ContentItemId, httpContext.RequestAborted);
                if (target is null)
                {
                    context.Updater.ModelState.AddModelError(
                        nameof(HomeCloudWidgetEditViewModel.LinksJson),
                        "Die ausgewählte interne Seite ist nicht verfügbar.");
                    return null;
                }
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = string.IsNullOrWhiteSpace(target.Title) ? "Interner Link" : target.Title;
                }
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
        if (input is null)
        {
            error = "Ungültige Linkdaten.";
            return false;
        }

        var type = string.Equals(input.LinkType, "internal", StringComparison.OrdinalIgnoreCase)
            ? "internal"
            : "external";
        input.LinkType = type;
        input.ContentItemId = input.ContentItemId?.Trim();
        if (type == "internal")
        {
            if (string.IsNullOrWhiteSpace(input.ContentItemId))
            {
                error = "Bitte eine interne Seite auswählen.";
                return false;
            }
            url = "";
            input.CheckStatus = false;
        }
        else
        {
            input.ContentItemId = null;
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
        }

        if (name.Length == 0 && type == "external")
        {
            name = url;
        }
        if (name.Length == 0 && type == "external")
        {
            error = "Bitte einen Namen oder eine Adresse angeben.";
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
                link.LinkType = input.LinkType;
                link.ContentItemId = input.ContentItemId;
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
                    LinkType = input.LinkType,
                    ContentItemId = input.ContentItemId,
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
