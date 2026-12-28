using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Liest Strata-Metriken serverseitig und bildet sie für das Dashboard ab.</summary>
public sealed class StrataWidgetService(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration)
{
    private const string DefaultMetricsUrl = "http://127.0.0.1:8084/metrics";

    public async Task<StrataWidgetViewModel> GetAsync(CancellationToken cancellationToken = default)
    {
        var model = new StrataWidgetViewModel();
        try
        {
            using var client = httpClientFactory.CreateClient("StrataMetrics");
            using var request = new HttpRequestMessage(HttpMethod.Get,
                configuration["Strata:MetricsUrl"] ?? DefaultMetricsUrl);
            request.Headers.Accept.ParseAdd("application/json");
            var keyEnvironment = configuration["Strata:ApiKeyEnv"];
            if (!string.IsNullOrWhiteSpace(keyEnvironment))
            {
                var key = Environment.GetEnvironmentVariable(keyEnvironment);
                if (string.IsNullOrWhiteSpace(key))
                {
                    model.Error = "Die konfigurierte Strata-API-Key-Umgebungsvariable ist nicht gesetzt.";
                    return model;
                }
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                model.Error = "Strata-Metriken nicht verfügbar.";
                return model;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = document.RootElement;
            var live = Object(root, "live");
            var last = FirstRequest(root);
            var totals = Object(root, "totals");
            var cache = Object(root, "conversation_cache");
            var state = Text(live, "state") ?? "idle";

            MapState(model, state, Text(live, "phase"), live, last);
            MapSpeed(model, state, live, last, totals);
            MapPrefill(model, state, live, last, totals);
            MapCache(model, cache);
            return model;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
            JsonException or InvalidOperationException)
        {
            model.Error = "Strata-Metriken nicht verfügbar.";
            return model;
        }
    }

    private static void MapState(
        StrataWidgetViewModel model, string state, string? phase, JsonElement? live, JsonElement? last)
    {
        if (state == "reading")
        {
            model.StateLabel = "Reading prompt";
            var promptTotal = Number(live, "prompt_total");
            var promptRead = Number(live, "prompt_read");
            if (promptTotal is > 0 && promptRead is not null)
            {
                var percent = promptRead.Value / promptTotal.Value * 100;
                model.StateDetail = $"{NumberText(promptRead, 0)} / {NumberText(promptTotal, 0)} tokens · {NumberText(percent, 0)}%";
            }
            else
            {
                model.StateDetail = $"{NumberText(Number(live, "prompt_tokens"), 0)} tokens";
            }
            return;
        }

        if (state == "generating")
        {
            model.StateLabel = Capitalize(phase) ?? "Generating";
            model.StateDetail = $"{NumberText(Number(live, "generated"), 0)} tokens · {NumberText(Number(live, "tok_s"), 1)} tok/s";
            return;
        }

        if (state == "unloaded")
        {
            model.StateLabel = "Unloaded";
            model.StateDetail = "Load brings it back. A message does too.";
            return;
        }

        model.StateLabel = "Waiting for a request";
        if (last is not null)
        {
            var output = Number(last, "output_tokens");
            model.StateDetail = $"last: {NumberText(output, 0)} tokens";
            if (output is > 1 && Number(last, "decode_tok_s") is { } decode && double.IsFinite(decode))
            {
                model.StateDetail += $" · at {NumberText(decode, 1)} tok/s";
            }
        }
    }

    private static void MapSpeed(
        StrataWidgetViewModel model, string state, JsonElement? live, JsonElement? last, JsonElement? totals)
    {
        var average = AverageDecode(totals);
        var lastDecode = LastDecode(last);
        double? speed = null;
        if (state == "generating")
        {
            speed = Number(live, "tok_s");
            model.MvSpeedLabel = "Decode now";
        }
        else if (average is not null)
        {
            speed = average;
            model.MvSpeedLabel = "Decode · run average";
        }
        else if (lastDecode is not null)
        {
            speed = lastDecode;
            model.MvSpeedLabel = "Decode last request";
        }
        else
        {
            model.MvSpeedLabel = "Decode";
        }
        model.MvSpeed = NumberText(speed, 1, "t/s");
    }

    private static void MapPrefill(
        StrataWidgetViewModel model, string state, JsonElement? live, JsonElement? last, JsonElement? totals)
    {
        double? prefill = null;
        if (state != "idle" && Number(live, "prefill_tok_s_mean") is { } current)
        {
            prefill = current;
            model.MvPrefillLabel = "Prefill now";
        }
        else
        {
            var promptTokens = Number(totals, "prompt_tokens") ?? 0;
            var reused = Number(totals, "reused") ?? 0;
            var readTokens = promptTokens - reused;
            var promptMs = Number(totals, "prompt_ms");
            if (readTokens > 0 && promptMs is > 0)
            {
                prefill = readTokens / (promptMs.Value / 1000);
                model.MvPrefillLabel = "Prefill · run average";
            }
            else if (last is not null)
            {
                var lastRead = Math.Max(0, (Number(last, "prompt_tokens") ?? 0) - (Number(last, "reused") ?? 0));
                var lastMs = Number(last, "prompt_ms");
                if (lastMs is > 0)
                {
                    prefill = lastRead / (lastMs.Value / 1000);
                    model.MvPrefillLabel = "Prefill last request";
                }
            }
        }
        if (model.MvPrefillLabel.Length == 0)
        {
            model.MvPrefillLabel = "Prefill";
        }
        model.MvPrefill = NumberText(prefill, 0, "t/s");
    }

    private static void MapCache(StrataWidgetViewModel model, JsonElement? cache)
    {
        if (Boolean(cache, "enabled") != true)
        {
            return;
        }
        model.CcSlotsText = $"{NumberText(Number(cache, "parked"), 0)} / {NumberText(Number(cache, "slots"), 0)}";
        var bytes = Number(cache, "bytes");
        var budgetMiB = Number(cache, "budget_mib");
        if (bytes is not null && budgetMiB is not null)
        {
            var used = bytes.Value / 1073741824d;
            var budget = budgetMiB.Value / 1024d;
            model.CcMemText = $"{used.ToString("F1", CultureInfo.InvariantCulture)} / {budget.ToString("F1", CultureInfo.InvariantCulture)} GB";
        }
        else
        {
            model.CcMemText = "– / – GB";
        }
    }

    private static double? AverageDecode(JsonElement? totals)
    {
        var output = Number(totals, "output_tokens");
        var decodeMs = Number(totals, "decode_ms");
        var requests = Number(totals, "requests") ?? 0;
        return output is not null && decodeMs is > 0 && output > Math.Max(1, requests)
            ? output.Value / (decodeMs.Value / 1000)
            : null;
    }

    private static double? LastDecode(JsonElement? last)
    {
        var output = Number(last, "output_tokens");
        var decode = Number(last, "decode_tok_s");
        return output is > 1 && decode is not null && double.IsFinite(decode.Value) ? decode : null;
    }

    private static JsonElement? Object(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static JsonElement? FirstRequest(JsonElement root)
    {
        if (!root.TryGetProperty("requests", out var requests) || requests.ValueKind != JsonValueKind.Array ||
            requests.GetArrayLength() == 0)
        {
            return null;
        }
        return requests[0];
    }

    private static string? Text(JsonElement? value, string name)
    {
        if (value is { } element && element.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.String)
        {
            return property.GetString();
        }
        return null;
    }

    private static double? Number(JsonElement? value, string name)
    {
        if (value is { } element && element.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var number))
        {
            return number;
        }
        return null;
    }

    private static bool? Boolean(JsonElement? value, string name)
    {
        if (value is { } element && element.TryGetProperty(name, out var property))
        {
            return property.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }
        return null;
    }

    private static string NumberText(double? value, int decimals, string? unit = null)
    {
        if (value is not { } number || !double.IsFinite(number))
        {
            return "–";
        }
        var text = number.ToString($"F{decimals}", CultureInfo.InvariantCulture);
        return unit is null ? text : $"{text} {unit}";
    }

    private static string? Capitalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return char.ToUpperInvariant(value[0]) + value[1..];
    }
}
