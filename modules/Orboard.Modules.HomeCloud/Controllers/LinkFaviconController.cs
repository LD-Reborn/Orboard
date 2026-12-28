using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>Autorisierte Favicon-Auflösung für Links-Widgets und den Editor.</summary>
[Authorize]
[Route("/w/{id:long}/links")]
public sealed class LinkFaviconController(HomeCloudStore store, LinkFaviconService favicons) : Controller
{
    [HttpGet("favicon")]
    public async Task<IActionResult> Resolve(
        long id, [FromQuery] string? url, CancellationToken cancellationToken)
    {
        if (!await IsLinksWidgetAsync(id, cancellationToken))
        {
            return NotFound();
        }
        if (string.IsNullOrWhiteSpace(url))
        {
            return BadRequest("Es wurde keine Zieladresse angegeben.");
        }

        var resolved = await favicons.ResolveAsync(url, cancellationToken);
        return resolved is null ? NotFound() : Json(new { url = resolved });
    }

    [HttpGet("favicon/image")]
    public async Task<IActionResult> ResolveImage(
        long id, [FromQuery] string? url, CancellationToken cancellationToken)
    {
        if (!await IsLinksWidgetAsync(id, cancellationToken))
        {
            return NotFound();
        }
        if (string.IsNullOrWhiteSpace(url))
        {
            return BadRequest("Es wurde keine Zieladresse angegeben.");
        }

        var resolved = await favicons.ResolveAsync(url, cancellationToken);
        return resolved is null ? NotFound() : Redirect(resolved);
    }

    [HttpGet("{linkId:long}/favicon")]
    public async Task<IActionResult> ResolveLink(
        long id, long linkId, CancellationToken cancellationToken)
    {
        var link = await GetLinkAsync(id, linkId, cancellationToken);
        if (link is null)
        {
            return NotFound();
        }

        var resolved = await favicons.ResolveAsync(link.Url, cancellationToken);
        return resolved is null ? NotFound() : Json(new { url = resolved });
    }

    [HttpGet("{linkId:long}/favicon/image")]
    public async Task<IActionResult> ResolveLinkImage(
        long id, long linkId, CancellationToken cancellationToken)
    {
        var link = await GetLinkAsync(id, linkId, cancellationToken);
        if (link is null)
        {
            return NotFound();
        }

        var resolved = await favicons.ResolveAsync(link.Url, cancellationToken);
        return resolved is null ? NotFound() : Redirect(resolved);
    }

    private async Task<bool> IsLinksWidgetAsync(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await store.GetAsync<WidgetInstance>(id, user.Id, HomeCloudKinds.Widget,
            cancellationToken);
        return instance?.Type == "links";
    }

    private async Task<LinkItem?> GetLinkAsync(long id, long linkId, CancellationToken cancellationToken)
    {
        if (!await IsLinksWidgetAsync(id, cancellationToken))
        {
            return null;
        }
        var user = HomeCloudUser.Current(User);
        var link = await store.GetAsync<LinkItem>(linkId, user.Id, HomeCloudKinds.Link, cancellationToken);
        return link?.InstanceId == id ? link : null;
    }
}
