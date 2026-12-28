using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrchardCore.ContentManagement;
using OrchardCore.Flows.Models;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.CmsMigrations;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

[Authorize]
[Route("cms-widget-config")]
public sealed class CmsWidgetConfigurationController(
    IContentManager contentManager,
    HomeCloudStore store,
    WeatherGeocodingService geocoding) : Controller
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    [HttpPost("weather/search")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> SearchWeather(
        [FromForm] string? query,
        [FromForm] string? contentItemId,
        CancellationToken cancellationToken)
    {
        var model = new HomeCloudWidgetEditViewModel
        {
            ContentItemId = contentItemId ?? "",
            Query = query?.Trim() ?? "",
        };
        if (model.Query.Length is < 2 or > 100)
        {
            model.Error = "Bitte einen Ort mit zwei bis 100 Zeichen suchen.";
            return PartialView("CmsWeatherResults", model);
        }

        try
        {
            model.Results = await geocoding.GeocodeAsync(model.Query, cancellationToken);
            if (model.Results.Count == 0)
            {
                model.Message = "Keine Orte gefunden.";
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            model.Error = "Die Ortssuche hat das Timeout überschritten.";
        }
        catch (HttpRequestException)
        {
            model.Error = "Open-Meteo Geocoding ist nicht erreichbar.";
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            model.Error = "Open-Meteo Geocoding lieferte eine ungültige Antwort.";
        }

        return PartialView("CmsWeatherResults", model);
    }

    [HttpPost("weather/reverse")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> ReverseWeatherPlace(
        [FromForm] string? latitude,
        [FromForm] string? longitude,
        CancellationToken cancellationToken)
    {
        if (!TryParseCoordinate(latitude, -90, 90, out var parsedLatitude) ||
            !TryParseCoordinate(longitude, -180, 180, out var parsedLongitude))
        {
            return BadRequest("Breiten- und Längengrad müssen gültige Koordinaten sein.");
        }

        try
        {
            var place = await geocoding.ReverseGeocodeAsync(parsedLatitude, parsedLongitude, cancellationToken);
            if (place is null)
            {
                return NotFound("Für diesen Punkt wurde kein Ort gefunden.");
            }

            return Json(new
            {
                name = place.Name,
                location = place.Location,
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(504, "Die Ortsermittlung hat das Timeout überschritten.");
        }
        catch (HttpRequestException)
        {
            return StatusCode(502, "Nominatim/OpenStreetMap ist nicht erreichbar.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return StatusCode(502, "Nominatim/OpenStreetMap lieferte eine ungültige Antwort.");
        }
    }

    [HttpPost("weather/place")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> SaveWeatherPlace(
        [FromForm] string? contentItemId,
        [FromForm] string? latitude,
        [FromForm] string? longitude,
        [FromForm] string? location,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contentItemId))
        {
            return BadRequest("Die ContentItem-ID fehlt.");
        }

        var page = await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Draft)
            ?? await contentManager.GetAsync(CmsContentMigrations.DefaultPageId, VersionOptions.Latest);
        if (page is null || !page.TryGet<FlowPart>(out var flowPart))
        {
            return NotFound();
        }

        var widget = flowPart.Widgets.FirstOrDefault(item => item.ContentItemId == contentItemId);
        if (widget is null || !widget.TryGet<HomeCloudWidgetPart>(out var part) ||
            !string.Equals(widget.ContentType, "HomeCloudWeatherWidget", StringComparison.Ordinal))
        {
            return NotFound();
        }

        if (!TryParseCoordinate(latitude, -90, 90, out var parsedLatitude) ||
            !TryParseCoordinate(longitude, -180, 180, out var parsedLongitude))
        {
            return BadRequest("Breiten- und Längengrad müssen gültige Koordinaten sein.");
        }

        var locationName = location?.Trim() ?? "";
        if (locationName.Length > 200)
        {
            return BadRequest("Der Ortsname darf höchstens 200 Zeichen lang sein.");
        }

        var config = JsonSerializer.Serialize(new WeatherConfig
        {
            Latitude = parsedLatitude,
            Longitude = parsedLongitude,
            Location = locationName,
        }, JsonOptions);
        widget.Alter<HomeCloudWidgetPart>(widgetPart => widgetPart.Config = config);
        page.Alter<FlowPart>(flow => flow.Widgets = flowPart.Widgets);
        part.Config = config;

        var user = HomeCloudUser.Current(User);
        var legacyType = CmsContentMigrations.LegacyTypeFor(widget.ContentType);
        var instance = await store.GetAsync<WidgetInstance>(part.LegacyWidgetId, user.Id,
            HomeCloudKinds.Widget, cancellationToken);
        if (instance is not null)
        {
            instance.Type = legacyType;
            instance.Config = part.Config;
            await store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget,
                cancellationToken: cancellationToken);
        }

        await contentManager.UpdateAsync(page);
        if (page.Published)
        {
            await contentManager.PublishAsync(page);
        }
        else
        {
            await contentManager.SaveDraftAsync(page);
        }

        var editUrl = $"/Admin/Contents/ContentItems/{CmsContentMigrations.DefaultPageId}/Edit";
        if (string.Equals(Request.Headers["X-Requested-With"].ToString(), "XMLHttpRequest",
            StringComparison.OrdinalIgnoreCase))
        {
            return Json(new
            {
                success = true,
                message = "Ort gespeichert.",
                redirectUrl = editUrl,
            });
        }

        return Redirect(editUrl);
    }

    private static bool TryParseCoordinate(string? value, double minimum, double maximum, out double result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
            !double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out result))
        {
            return false;
        }
        return double.IsFinite(result) && result >= minimum && result <= maximum;
    }
}
