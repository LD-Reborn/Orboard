using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Minimaler Streamable-HTTP-MCP-Client für die ockb-Tools.</summary>
public sealed class KnowledgeBaseMcpClient(
    IHttpClientFactory httpClientFactory,
    KnowledgeBaseSecurityService security)
{
    private const string ProtocolVersion = "2024-11-05";

    public async Task<JsonNode?> CallToolAsync(
        string url, string? token, string tool, JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        url = security.NormalizeUrl(url);
        using var client = httpClientFactory.CreateClient("HomeCloudKnowledgeBase");
        string? sessionId = null;
        try
        {
            var initialize = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "Orboard",
                        ["version"] = "1.0",
                    },
                },
            };
            var initialized = await SendAsync(client, url, token, initialize, null, cancellationToken);
            sessionId = initialized.SessionId;
            ParseRpc(initialized.Body);

            var initializedNotification = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
                ["params"] = new JsonObject(),
            };
            await SendAsync(client, url, token, initializedNotification, sessionId, cancellationToken);

            var call = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = tool,
                    ["arguments"] = arguments,
                },
            };
            var response = await SendAsync(client, url, token, call, sessionId, cancellationToken);
            return ReadToolResult(response.Body);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                await TryDeleteSessionAsync(client, url, token, sessionId);
            }
        }
    }

    private static async Task<RpcResponse> SendAsync(
        HttpClient client, string url, string? token, JsonObject payload,
        string? sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        AddHeaders(request, token, sessionId);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Der KnowledgeBaseMCP-Endpunkt ist nicht erreichbar oder hat den Request abgelehnt.");
        }
        response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues);
        return new RpcResponse(body, sessionValues?.FirstOrDefault());
    }

    private static async Task TryDeleteSessionAsync(
        HttpClient client, string url, string? token, string sessionId)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, url);
            AddHeaders(request, token, sessionId);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None);
        }
        catch
        {
            // Session-Cleanup ist best effort und darf kein Tool-Ergebnis überschreiben.
        }
    }

    private static void AddHeaders(HttpRequestMessage request, string? token, string? sessionId)
    {
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    private static JsonObject ParseRpc(string body)
    {
        var json = ExtractJson(body);
        if (JsonNode.Parse(json) is not JsonObject response || response["error"] is not null)
        {
            throw new InvalidOperationException("Der KnowledgeBaseMCP-Endpunkt hat einen ungültigen Response geliefert.");
        }
        return response;
    }

    private static JsonNode? ReadToolResult(string body)
    {
        var response = ParseRpc(body);
        if (response["result"] is not JsonObject result)
        {
            throw new InvalidOperationException("Der KnowledgeBaseMCP-Endpunkt hat keinen Tool-Result geliefert.");
        }
        if (result["isError"] is JsonValue errorValue && errorValue.TryGetValue<bool>(out var isError) && isError)
        {
            throw new InvalidOperationException("Das KnowledgeBaseMCP-Tool hat den Request abgelehnt.");
        }

        // Strukturierte Ergebnisse sind für die Synchronisation maßgeblich.
        var structured = result["structuredContent"] ?? result["structured_content"];
        if (structured is not null)
        {
            return structured.DeepClone();
        }

        if (result["content"] is JsonArray content)
        {
            foreach (var item in content.OfType<JsonObject>())
            {
                if (item["type"]?.GetValue<string>() != "text" ||
                    item["text"]?.GetValue<string>() is not { } text)
                {
                    continue;
                }
                try
                {
                    return JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    return new JsonObject
                    {
                        ["text"] = text,
                        ["textOnly"] = true,
                    };
                }
            }
        }
        return null;
    }

    private static string ExtractJson(string body)
    {
        var text = body.Trim();
        if (text.Length == 0)
        {
            throw new InvalidOperationException("Der KnowledgeBaseMCP-Endpunkt hat eine leere Response geliefert.");
        }
        if (!text.StartsWith("data:", StringComparison.Ordinal) &&
            !text.Contains("\ndata:", StringComparison.Ordinal))
        {
            return text;
        }

        var data = text.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line[5..].Trim())
            .LastOrDefault(line => line.Length > 0);
        return data ?? throw new InvalidOperationException("Der KnowledgeBaseMCP-Endpunkt hat keine JSON-Response geliefert.");
    }

    private sealed record RpcResponse(string Body, string? SessionId);
}
