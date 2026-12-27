using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>
/// HTTP-Endpunkt für den zustandslosen MCP-Streamable-HTTP-Transport.
/// Die Authentifizierung erfolgt ausschließlich über den HomeCloud-Bearer-Token.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class McpController : Controller
{
    private readonly HomeCloudStore _store;
    private readonly OrchardAccountService _accounts;

    public McpController(HomeCloudStore store, OrchardAccountService accounts)
    {
        _store = store;
        _accounts = accounts;
    }

    [HttpPost("/mcp")]
    public async Task<IActionResult> Post(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        var token = BearerToken();
        if (token is null)
        {
            return UnauthorizedResult();
        }

        var hash = HashToken(token);
        var access = await _store.FindByKeyAsync<AssistantAccess>(HomeCloudKinds.Assistant, hash, cancellationToken);
        // Altdaten können den Hex-Hash in Kleinbuchstaben gespeichert haben.
        access ??= await _store.FindByKeyAsync<AssistantAccess>(HomeCloudKinds.Assistant,
            hash.ToLowerInvariant(), cancellationToken);
        if (access is null || !string.Equals(access.Hash, hash, StringComparison.OrdinalIgnoreCase) ||
            !await _accounts.IsAllowedAsync(access.UserId))
        {
            return UnauthorizedResult();
        }

        var body = await ReadBodyAsync(cancellationToken);
        if (body is null)
        {
            return StatusCode(StatusCodes.Status413RequestEntityTooLarge);
        }

        // Nur ein gültiger, vollständig gelesener Request aktualisiert den Zugang.
        access.LastUsedAt = DateTimeOffset.UtcNow;
        await _store.SaveAsync(access, access.UserId, access.UserName, HomeCloudKinds.Assistant,
            hash, cancellationToken);

        // McpService wird bewusst pro Request erzeugt: kein Sitzungs- oder
        // Protokollzustand wird zwischen Streamable-HTTP-Requests gehalten.
        var json = await new McpService(_store).HandleAsync(body, access, cancellationToken);
        if (json is null)
        {
            return StatusCode(StatusCodes.Status202Accepted);
        }

        return Content(json, "application/json; charset=utf-8");
    }

    private string? BearerToken()
    {
        var authorization = Request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        if (!authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorization[scheme.Length..].Trim();
        const string prefix = "homecloud_";
        return token.StartsWith(prefix, StringComparison.Ordinal) && token.Length > prefix.Length
            ? token
            : null;
    }

    private async Task<byte[]?> ReadBodyAsync(CancellationToken cancellationToken)
    {
        if (Request.ContentLength > McpService.MaxRequestBytes)
        {
            return null;
        }

        using var body = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var remaining = McpService.MaxRequestBytes + 1 - (int)body.Length;
            if (remaining <= 0)
            {
                return null;
            }

            var read = await Request.Body.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (body.Length + read > McpService.MaxRequestBytes)
            {
                return null;
            }

            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }

    private IActionResult UnauthorizedResult()
    {
        Response.Headers.WWWAuthenticate = "Bearer realm=\"mcp\"";
        return Unauthorized();
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
