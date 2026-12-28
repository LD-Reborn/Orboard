using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>Widget-spezifische Endpunkte für Wetter und Wake-on-LAN.</summary>
[Authorize]
public sealed class WidgetToolsController : Controller
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    // Fallback für Module ohne zusätzliche Startup-Registrierung. Ein registrierter
    // HttpClient/IHttpClientFactory beziehungsweise IWeatherService hat Vorrang.
    private static readonly HttpClient FallbackHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private readonly HomeCloudStore _store;
    private readonly IWeatherService _weather;
    private readonly IWakeOnLanService _wol;
    private readonly HttpClient _httpClient;

    public WidgetToolsController(HomeCloudStore store, IServiceProvider services)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(services);
        _httpClient = services.GetService<HttpClient>()
            ?? services.GetService<IHttpClientFactory>()?.CreateClient("Orboard.HomeCloud")
            ?? FallbackHttpClient;
        _weather = services.GetService<IWeatherService>() ?? new WeatherService(_httpClient);
        _wol = services.GetService<IWakeOnLanService>() ?? new WakeOnLanService();
    }

    [HttpGet("/w/{id:long}/weather/edit")]
    public async Task<IActionResult> EditWeather(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "weather", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var model = CreateWeatherModel(instance);
        if (TryReadWeatherConfig(instance, out var config, out var error))
        {
            ApplyWeatherConfig(model, config);
        }
        else
        {
            model.Error = error;
        }

        return PartialView("Widgets/WeatherEdit", model);
    }

    [HttpPost("/w/{id:long}/weather/search")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> SearchWeather(
        long id,
        [FromForm] string? query,
        [FromQuery] string? q,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "weather", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var model = CreateWeatherModel(instance);
        model.Query = (query ?? q ?? string.Empty).Trim();
        if (model.Query.Length is < 2 or > 100)
        {
            model.Error = "Bitte einen Ort mit zwei bis 100 Zeichen suchen.";
            return WeatherEditResult(model, StatusCodes.Status422UnprocessableEntity, search: true);
        }

        try
        {
            model.Results = await GeocodeAsync(model.Query, cancellationToken);
            if (model.Results.Count == 0)
            {
                model.Message = "Keine Orte gefunden.";
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            model.Error = "Die Ortssuche hat das Timeout überschritten.";
            return WeatherEditResult(model, StatusCodes.Status504GatewayTimeout, search: true);
        }
        catch (HttpRequestException)
        {
            model.Error = "Open-Meteo Geocoding ist nicht erreichbar.";
            return WeatherEditResult(model, StatusCodes.Status502BadGateway, search: true);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            model.Error = "Open-Meteo Geocoding lieferte eine ungültige Antwort.";
            return WeatherEditResult(model, StatusCodes.Status502BadGateway, search: true);
        }

        return WeatherEditResult(model, search: true);
    }

    [HttpPut("/w/{id:long}/weather/place")]
    [HttpPost("/w/{id:long}/weather/place")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> SaveWeatherPlace(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "weather", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var model = CreateWeatherModel(instance);
        WeatherPlaceInput? input;
        try
        {
            input = await ReadWeatherPlaceInputAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            model.Error = "Die Ortsconfiguration konnte nicht gelesen werden.";
            return WeatherEditResult(model, StatusCodes.Status400BadRequest);
        }

        if (!TryCreateWeatherConfig(input, out var config, out var error))
        {
            model.Latitude = input?.Latitude;
            model.Longitude = input?.Longitude;
            model.Location = input?.Location ?? string.Empty;
            model.Error = error;
            return WeatherEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }

        instance.Config = JsonSerializer.Serialize(config, JsonOptions);
        await _store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget,
            cancellationToken: cancellationToken);
        ApplyWeatherConfig(model, config);
        model.Message = "Ort gespeichert.";
        return WeatherEditResult(model);
    }

    [HttpGet("/w/{id:long}/weather/data")]
    public async Task<IActionResult> GetWeatherData(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "weather", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var model = CreateWeatherModel(instance);
        if (!TryReadWeatherConfig(instance, out var config, out var configError))
        {
            model.Error = configError;
            return WeatherEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }
        ApplyWeatherConfig(model, config);

        WeatherResult result;
        try
        {
            result = await _weather.GetWeatherAsync(config.Latitude, config.Longitude, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            model.Error = "Die Wetterabfrage hat das Timeout überschritten.";
            return WeatherEditResult(model, StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            model.Error = "Open-Meteo ist nicht erreichbar.";
            return WeatherEditResult(model, StatusCodes.Status502BadGateway);
        }

        model.Weather = result.Data;
        model.Error = result.Error;
        if (!result.IsSuccess)
        {
            return WeatherEditResult(model, StatusCodes.Status502BadGateway);
        }

        if (WantsJson())
        {
            var data = result.Data!;
            return JsonResponse(new
            {
                success = true,
                location = config.Location,
                data,
                current = data.Current,
                daily = data.Daily,
            });
        }

        return WeatherEditResult(model);
    }

    [HttpGet("/w/{id:long}/wol/edit")]
    public async Task<IActionResult> EditWol(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        return PartialView("Widgets/WolEdit", await CreateWolModelAsync(instance, user, cancellationToken: cancellationToken));
    }

    [HttpGet("/w/{id:long}/wol/manager")]
    public async Task<IActionResult> WolManager(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        return PartialView("WolDeviceManager", await CreateWolModelAsync(instance, user, cancellationToken: cancellationToken));
    }

    [HttpPost("/w/{id:long}/wol")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> CreateWolDevice(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var model = await CreateWolModelAsync(instance, user, cancellationToken: cancellationToken);
        WolDeviceInput? input;
        try
        {
            input = await ReadWolDeviceInputAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            model.Error = "Die Gerätedaten konnten nicht gelesen werden.";
            return WolEditResult(model, StatusCodes.Status400BadRequest);
        }

        if (!TryValidateDeviceInput(input, out var name, out var mac, out var ip, out var icon,
                out var visible, out var error))
        {
            model.Error = error;
            return WolEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }

        var devices = await GetDevicesAsync(id, user.Id, cancellationToken);
        if (devices.Any(device => string.Equals(device.Mac, mac, StringComparison.OrdinalIgnoreCase)))
        {
            model.Error = "Ein Gerät mit dieser MAC-Adresse ist schon in der Liste.";
            return WolEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }

        var device = new WolDevice
        {
            InstanceId = id,
            Name = name,
            Mac = mac,
            Ip = ip,
            Icon = icon,
            Visible = visible,
            Sort = devices.Count,
        };
        await _store.SaveAsync(device, user.Id, user.Name, HomeCloudKinds.WolDevice,
            cancellationToken: cancellationToken);
        model = await CreateWolModelAsync(instance, user, "Gerät hinzugefügt.", cancellationToken: cancellationToken);
        return WolEditResult(model);
    }

    [HttpPut("/w/{id:long}/wol/{deviceId:long}")]
    [HttpPost("/w/{id:long}/wol/{deviceId:long}")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> UpdateWolDevice(
        long id,
        long deviceId,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        var device = await GetDeviceAsync(id, deviceId, user.Id, cancellationToken);
        if (instance is null || device is null)
        {
            return NotFound();
        }

        var model = await CreateWolModelAsync(instance, user, cancellationToken: cancellationToken);
        WolDeviceInput? input;
        try
        {
            input = await ReadWolDeviceInputAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            model.Error = "Die Gerätedaten konnten nicht gelesen werden.";
            return WolEditResult(model, StatusCodes.Status400BadRequest);
        }

        if (!TryValidateDeviceInput(input, out var name, out var mac, out var ip, out var icon,
                out var visible, out var error))
        {
            model.Error = error;
            return WolEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }

        var devices = await GetDevicesAsync(id, user.Id, cancellationToken);
        if (devices.Any(item => item.Id != deviceId && string.Equals(item.Mac, mac, StringComparison.OrdinalIgnoreCase)))
        {
            model.Error = "Ein anderes Gerät hat schon diese MAC-Adresse.";
            return WolEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }

        device.Name = name;
        device.Mac = mac;
        device.Ip = ip;
        device.Icon = icon;
        device.Visible = visible;
        await _store.SaveAsync(device, user.Id, user.Name, HomeCloudKinds.WolDevice,
            cancellationToken: cancellationToken);
        model = await CreateWolModelAsync(instance, user, "Gerät gespeichert.", cancellationToken: cancellationToken);
        return WolEditResult(model);
    }

    [HttpDelete("/w/{id:long}/wol/{deviceId:long}")]
    [HttpPost("/w/{id:long}/wol/{deviceId:long}/delete")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> DeleteWolDevice(
        long id,
        long deviceId,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        var device = await GetDeviceAsync(id, deviceId, user.Id, cancellationToken);
        if (instance is null || device is null)
        {
            return NotFound();
        }

        await _store.DeleteAsync(device.Id, user.Id, HomeCloudKinds.WolDevice, cancellationToken);
        var model = await CreateWolModelAsync(instance, user, "Gerät gelöscht.", cancellationToken: cancellationToken);
        return WolEditResult(model);
    }

    [HttpGet("/w/{id:long}/wol/status")]
    [HttpGet("/w/{id:long}/wol/{deviceId:long}/status")]
    [HttpGet("/w/{id:long}/wol/status/{deviceId:long}")]
    public async Task<IActionResult> GetWolStatus(
        long id,
        long? deviceId,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        IReadOnlyList<WolDevice> devices;
        if (deviceId is long wantedId)
        {
            var wanted = await GetDeviceAsync(id, wantedId, user.Id, cancellationToken);
            if (wanted is null)
            {
                return NotFound();
            }
            devices = [wanted];
        }
        else
        {
            devices = await GetDevicesAsync(id, user.Id, cancellationToken);
        }

        var validDevices = new List<WolDevice>();
        var statuses = new Dictionary<long, WolDeviceStatus>();
        foreach (var device in devices)
        {
            if (!_wol.TryNormalizeMacAddress(device.Mac, out var mac))
            {
                statuses[device.Id] = new WolDeviceStatus
                {
                    Id = device.Id,
                    InstanceId = device.InstanceId,
                    Name = device.Name,
                    Mac = device.Mac,
                    StoredIp = device.Ip,
                    Online = false,
                    Error = "Ungültige MAC-Adresse.",
                };
                continue;
            }
            device.Mac = mac;
            validDevices.Add(device);
        }

        IReadOnlyList<WolDevice> found = validDevices.Count == 0
            ? []
            : await _wol.ScanAsync(validDevices, cancellationToken);
        var foundById = found.ToDictionary(device => device.Id);
        var reachability = await Task.WhenAll(validDevices.Select(device =>
            _wol.IsReachableAsync(device, cancellationToken)));
        for (var index = 0; index < validDevices.Count; index++)
        {
            var device = validDevices[index];
            foundById.TryGetValue(device.Id, out var foundDevice);
            statuses[device.Id] = new WolDeviceStatus
            {
                Id = device.Id,
                InstanceId = device.InstanceId,
                Name = device.Name,
                Mac = device.Mac,
                Ip = foundDevice?.Ip ?? device.Ip,
                StoredIp = device.Ip,
                Online = reachability[index],
            };
        }

        return JsonResponse(new
        {
            instanceId = id,
            devices = devices.Select(device => statuses[device.Id]).ToList(),
        });
    }

    [HttpPost("/w/{id:long}/wol/{deviceId:long}/wake")]
    [HttpPost("/w/{id:long}/wol/wake/{deviceId:long}")]
    [HttpPost("/w/{id:long}/wol/wake")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> WakeWolDevice(
        long id,
        long deviceId,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        var device = await GetDeviceAsync(id, deviceId, user.Id, cancellationToken);
        if (instance is null || device is null)
        {
            return NotFound();
        }

        var model = await CreateWolModelAsync(instance, user, cancellationToken: cancellationToken);
        string? broadcastAddress;
        try
        {
            broadcastAddress = await ReadBroadcastAddressAsync(cancellationToken);
        }
        catch (JsonException)
        {
            model.Error = "Die Wake-on-LAN-Anfrage ist ungültig.";
            return WolEditResult(model, StatusCodes.Status400BadRequest);
        }

        if (!_wol.TryNormalizeMacAddress(device.Mac, out var mac))
        {
            model.Error = "Die MAC-Adresse des Geräts ist ungültig.";
            return WolEditResult(model, StatusCodes.Status422UnprocessableEntity);
        }
        device.Mac = mac;

        try
        {
            await _wol.SendAsync(device, broadcastAddress, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            model.Error = exception.Message;
            return WolEditResult(model, StatusCodes.Status400BadRequest);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            model.Error = "Das Wake-on-LAN-Paket konnte nicht gesendet werden.";
            return WolEditResult(model, StatusCodes.Status502BadGateway);
        }

        model = await CreateWolModelAsync(instance, user, $"Magic-Paket an {mac} gesendet.",
            cancellationToken: cancellationToken);
        return WolEditResult(model);
    }

    [HttpPost("/w/{id:long}/wol/scan")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> ScanWolDevices(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var devices = await GetDevicesAsync(id, user.Id, cancellationToken);
        var validDevices = new List<WolDevice>();
        var invalidCount = 0;
        foreach (var device in devices)
        {
            if (!_wol.TryNormalizeMacAddress(device.Mac, out var mac))
            {
                invalidCount++;
                continue;
            }
            if (device.Mac != mac)
            {
                device.Mac = mac;
                await _store.SaveAsync(device, user.Id, user.Name, HomeCloudKinds.WolDevice,
                    cancellationToken: cancellationToken);
            }
            validDevices.Add(device);
        }

        IReadOnlyList<WolDevice> found = [];
        try
        {
            if (validDevices.Count > 0)
            {
                found = await _wol.ScanAsync(validDevices, cancellationToken);
            }
        }
        catch (ArgumentException exception)
        {
            var errorModel = await CreateWolModelAsync(instance, user,
                error: exception.Message, cancellationToken: cancellationToken);
            return WolEditResult(errorModel, StatusCodes.Status422UnprocessableEntity);
        }

        var foundById = found.ToDictionary(device => device.Id);
        foreach (var device in validDevices)
        {
            if (!foundById.TryGetValue(device.Id, out var foundDevice) || device.Ip == foundDevice.Ip)
            {
                continue;
            }
            device.Ip = foundDevice.Ip;
            await _store.SaveAsync(device, user.Id, user.Name, HomeCloudKinds.WolDevice,
                cancellationToken: cancellationToken);
        }

        var message = $"{found.Count} Gerät(e) in der Nachbartabelle gefunden.";
        var scanError = invalidCount > 0
            ? $"{invalidCount} Gerät(e) mit ungültiger MAC-Adresse wurden übersprungen."
            : null;
        var model = await CreateWolModelAsync(instance, user, message, scanError, cancellationToken);
        return WolEditResult(model);
    }

    [HttpPost("/w/{id:long}/wol/manager/scan")]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> ScanWolDevicesForManager(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, "wol", cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        var devices = await GetDevicesAsync(id, user.Id, cancellationToken);
        var knownMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (_wol.TryNormalizeMacAddress(device.Mac, out var mac))
            {
                knownMacs.Add(mac);
            }
        }

        var results = await _wol.ScanNetworkAsync(cancellationToken);
        foreach (var result in results)
        {
            result.AlreadyAdded = knownMacs.Contains(result.Mac);
        }

        var model = await CreateWolModelAsync(instance, user, cancellationToken: cancellationToken);
        model.ScanResults = results;
        return PartialView("WolScanResults", model);
    }

    private async Task<IReadOnlyList<WeatherPlaceChoice>> GeocodeAsync(
        string query,
        CancellationToken cancellationToken)
    {
        // Die URL ist fest und HTTPS-only; kein Client- oder Request-URI wird übernommen.
        var uri = new Uri(
            "https://geocoding-api.open-meteo.com/v1/search?name=" + Uri.EscapeDataString(query)
            + "&count=8&language=de&format=json",
            UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("Nur HTTPS ist für die Ortssuche zulässig.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Open-Meteo Geocoding antwortete mit HTTP {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<GeocodingResponse>(
            JsonOptions,
            timeout.Token);
        var results = new List<WeatherPlaceChoice>();
        foreach (var item in payload?.Results ?? [])
        {
            if (item is null
                || string.IsNullOrWhiteSpace(item.Name)
                || item.Latitude is null
                || item.Longitude is null)
            {
                continue;
            }
            var latitude = item.Latitude.GetValueOrDefault();
            var longitude = item.Longitude.GetValueOrDefault();
            if (!double.IsFinite(latitude)
                || !double.IsFinite(longitude)
                || latitude is < -90 or > 90
                || longitude is < -180 or > 180)
            {
                continue;
            }

            var location = string.Join(", ", new[] { item.Name.Trim(), item.Admin1, item.Country }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim()));
            results.Add(new WeatherPlaceChoice
            {
                Name = item.Name.Trim(),
                Latitude = latitude,
                Longitude = longitude,
                Admin1 = item.Admin1,
                Country = item.Country,
                CountryCode = item.CountryCode,
                Location = location,
            });
            if (results.Count == 8)
            {
                break;
            }
        }
        return results;
    }

    private async Task<WeatherPlaceInput?> ReadWeatherPlaceInputAsync(CancellationToken cancellationToken)
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            return new WeatherPlaceInput
            {
                Latitude = ParseDouble(form["latitude"].ToString()),
                Longitude = ParseDouble(form["longitude"].ToString()),
                Location = form["location"].ToString(),
            };
        }

        if (Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            return await JsonSerializer.DeserializeAsync<WeatherPlaceInput>(
                Request.Body,
                JsonOptions,
                cancellationToken);
        }

        return new WeatherPlaceInput
        {
            Latitude = ParseDouble(Request.Query["latitude"].ToString()),
            Longitude = ParseDouble(Request.Query["longitude"].ToString()),
            Location = Request.Query["location"].ToString(),
        };
    }

    private async Task<WolDeviceInput?> ReadWolDeviceInputAsync(CancellationToken cancellationToken)
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            return new WolDeviceInput
            {
                Name = form["name"].ToString(),
                Mac = form["mac"].ToString(),
                Ip = form["ip"].ToString(),
                Icon = form["icon"].ToString(),
                Visible = ParseBool(form["visible"].ToString()),
            };
        }

        if (Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            return await JsonSerializer.DeserializeAsync<WolDeviceInput>(
                Request.Body,
                JsonOptions,
                cancellationToken);
        }

        return new WolDeviceInput
        {
            Name = Request.Query["name"].ToString(),
            Mac = Request.Query["mac"].ToString(),
            Ip = Request.Query["ip"].ToString(),
            Icon = Request.Query["icon"].ToString(),
            Visible = ParseBool(Request.Query["visible"].ToString()),
        };
    }

    private async Task<string?> ReadBroadcastAddressAsync(CancellationToken cancellationToken)
    {
        string? value;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            value = form["broadcastAddress"].ToString();
            if (string.IsNullOrWhiteSpace(value))
            {
                value = form["broadcast"].ToString();
            }
        }
        else if (Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
            && Request.ContentLength is > 0)
        {
            var input = await JsonSerializer.DeserializeAsync<WolWakeInput>(
                Request.Body,
                JsonOptions,
                cancellationToken);
            value = input?.BroadcastAddress ?? input?.Broadcast;
        }
        else
        {
            value = Request.Query["broadcastAddress"].ToString();
            if (string.IsNullOrWhiteSpace(value))
            {
                value = Request.Query["broadcast"].ToString();
            }
        }

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryReadWeatherConfig(
        WidgetInstance instance,
        out WeatherConfig config,
        out string? error)
    {
        config = new WeatherConfig();
        if (string.IsNullOrWhiteSpace(instance.Config))
        {
            error = "Es ist kein Wetterort konfiguriert.";
            return false;
        }
        try
        {
            var input = JsonSerializer.Deserialize<WeatherPlaceInput>(instance.Config, JsonOptions);
            return TryCreateWeatherConfig(input, out config, out error);
        }
        catch (JsonException)
        {
            error = "Die gespeicherte Wetterkonfiguration ist ungültig.";
            return false;
        }
    }

    private static bool TryCreateWeatherConfig(
        WeatherPlaceInput? input,
        out WeatherConfig config,
        out string? error)
    {
        config = new WeatherConfig();
        var latitude = input?.Latitude ?? double.NaN;
        var longitude = input?.Longitude ?? double.NaN;
        if (!double.IsFinite(latitude) || latitude is < -90 or > 90)
        {
            error = "Breitengrad muss zwischen -90 und 90 liegen.";
            return false;
        }
        if (!double.IsFinite(longitude) || longitude is < -180 or > 180)
        {
            error = "Längengrad muss zwischen -180 und 180 liegen.";
            return false;
        }

        var location = input?.Location?.Trim() ?? string.Empty;
        if (location.Length > 200)
        {
            error = "Der Ortsname darf höchstens 200 Zeichen lang sein.";
            return false;
        }

        config = new WeatherConfig
        {
            Latitude = latitude,
            Longitude = longitude,
            Location = location,
        };
        error = null;
        return true;
    }

    private bool TryValidateDeviceInput(
        WolDeviceInput? input,
        out string name,
        out string mac,
        out string ip,
        out string icon,
        out bool visible,
        out string? error)
    {
        name = input?.Name?.Trim() ?? string.Empty;
        mac = string.Empty;
        ip = input?.Ip?.Trim() ?? string.Empty;
        icon = input?.Icon?.Trim() ?? string.Empty;
        // Geräte werden grundsätzlich angezeigt; die frühere Sichtbar-Checkbox ist entfernt.
        visible = true;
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
        if (!_wol.TryNormalizeMacAddress(input?.Mac, out mac))
        {
            error = "Bitte eine gültige MAC-Adresse eingeben.";
            return false;
        }
        if (ip.Length > 0
            && (!IPAddress.TryParse(ip, out var address)
                || address.AddressFamily != AddressFamily.InterNetwork))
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

    private async Task<WidgetInstance?> GetInstanceAsync(
        long id,
        string userId,
        string expectedType,
        CancellationToken cancellationToken)
    {
        var instance = await _store.GetAsync<WidgetInstance>(
            id,
            userId,
            HomeCloudKinds.Widget,
            cancellationToken);
        return instance is not null && instance.Type == expectedType ? instance : null;
    }

    private async Task<WolDevice?> GetDeviceAsync(
        long instanceId,
        long deviceId,
        string userId,
        CancellationToken cancellationToken)
    {
        var device = await _store.GetAsync<WolDevice>(
            deviceId,
            userId,
            HomeCloudKinds.WolDevice,
            cancellationToken);
        return device is not null && device.InstanceId == instanceId ? device : null;
    }

    private async Task<IReadOnlyList<WolDevice>> GetDevicesAsync(
        long instanceId,
        string userId,
        CancellationToken cancellationToken)
    {
        var devices = await _store.ListAsync<WolDevice>(
            userId,
            HomeCloudKinds.WolDevice,
            cancellationToken);
        return devices
            .Where(device => device.InstanceId == instanceId)
            .OrderBy(device => device.Sort)
            .ThenBy(device => device.Id)
            .ToList();
    }

    private async Task<WolEditViewModel> CreateWolModelAsync(
        WidgetInstance instance,
        HomeCloudUserContext user,
        string? message = null,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        return new WolEditViewModel
        {
            Instance = instance,
            Devices = await GetDevicesAsync(instance.Id, user.Id, cancellationToken),
            Message = message,
            Error = error,
        };
    }

    private static WeatherEditViewModel CreateWeatherModel(WidgetInstance instance) => new()
    {
        Instance = instance,
    };

    private static void ApplyWeatherConfig(WeatherEditViewModel model, WeatherConfig config)
    {
        model.Latitude = config.Latitude;
        model.Longitude = config.Longitude;
        model.Location = config.Location;
    }

    private static double? ParseDouble(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            || double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out result))
        {
            return result;
        }
        return null;
    }

    private static bool ParseBool(string? value) =>
        value?.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes" or "ja";

    private bool WantsJson()
    {
        if (string.Equals(Request.Query["format"].ToString(), "json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var accept = Request.Headers.Accept.ToString();
        if (accept.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (Request.Headers["HX-Request"].ToString() == "true")
        {
            return false;
        }
        return !accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private IActionResult WeatherEditResult(
        WeatherEditViewModel model,
        int? statusCode = null,
        bool search = false)
    {
        var success = statusCode is null || statusCode.Value < 400;
        if (WantsJson())
        {
            if (search && success)
            {
                return JsonResponse(model.Results, statusCode);
            }
            return JsonResponse(new
            {
                success,
                instanceId = model.Instance.Id,
                latitude = model.Latitude,
                longitude = model.Longitude,
                location = model.Location,
                query = model.Query,
                results = model.Results,
                weather = model.Weather,
                message = model.Message,
                error = model.Error,
            }, statusCode);
        }

        if (statusCode is int code)
        {
            Response.StatusCode = code;
        }
        return PartialView("Widgets/WeatherEdit", model);
    }

    private IActionResult WolEditResult(WolEditViewModel model, int? statusCode = null)
    {
        var success = statusCode is null || statusCode.Value < 400;
        if (WantsJson())
        {
            var devices = model.Devices.Select(device => new
            {
                id = device.Id,
                instanceId = device.InstanceId,
                name = device.Name,
                icon = device.Icon,
                mac = device.Mac,
                ip = device.Ip,
                sort = device.Sort,
                visible = device.Visible,
            }).ToList();
            return JsonResponse(new
            {
                success,
                instanceId = model.Instance.Id,
                devices,
                message = model.Message,
                error = model.Error,
            }, statusCode);
        }

        if (statusCode is int code)
        {
            Response.StatusCode = code;
        }
        return PartialView("Widgets/WolEdit", model);
    }

    private static IActionResult JsonResponse(object value, int? statusCode = null) =>
        new JsonResult(value)
        {
            StatusCode = statusCode,
        };

}

public sealed class WeatherEditViewModel
{
    public WidgetInstance Instance { get; set; } = new();
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string Location { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    public IReadOnlyList<WeatherPlaceChoice> Results { get; set; } = [];
    public WeatherData? Weather { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    public string Path => $"/w/{Instance.Id}";
}

public sealed class WeatherPlaceChoice
{
    public string Name { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? Admin1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string Location { get; set; } = string.Empty;
}

public sealed class WeatherPlaceInput
{
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? Location { get; set; }
}

public sealed class WeatherConfig
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string Location { get; set; } = string.Empty;
}

public sealed class WolEditViewModel
{
    public WidgetInstance Instance { get; set; } = new();
    public IReadOnlyList<WolDevice> Devices { get; set; } = [];
    public IReadOnlyList<WolDeviceScanResult> ScanResults { get; set; } = [];
    public string? Message { get; set; }
    public string? Error { get; set; }
    public string Path => $"/w/{Instance.Id}";
}

public sealed class WolDeviceInput
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Mac { get; set; }
    public string? Ip { get; set; }
    public string? Icon { get; set; }
    public bool Visible { get; set; }
}

public sealed class WolWakeInput
{
    public string? BroadcastAddress { get; set; }
    public string? Broadcast { get; set; }
}

public sealed class WolDeviceStatus
{
    public long Id { get; set; }
    public long InstanceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Mac { get; set; } = string.Empty;
    public string? Ip { get; set; }
    public string? StoredIp { get; set; }
    public bool Online { get; set; }
    public string? Error { get; set; }
}

public sealed class GeocodingResponse
{
    [JsonPropertyName("results")]
    public List<GeocodingResult?>? Results { get; set; }
}

public sealed class GeocodingResult
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("latitude")]
    public double? Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double? Longitude { get; set; }

    [JsonPropertyName("admin1")]
    public string? Admin1 { get; set; }

    [JsonPropertyName("country")]
    public string? Country { get; set; }

    [JsonPropertyName("country_code")]
    public string? CountryCode { get; set; }
}
