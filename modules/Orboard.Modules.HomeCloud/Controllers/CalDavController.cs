using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OrchardCore.Users.Services;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

/// <summary>
/// CalDAV-Endpunkte mit manueller Basic Auth. [AllowAnonymous] und das Ignorieren des
/// Antiforgery-Tokens verhindern eine Abhängigkeit von OrchardCore-Browser-Session/CSRF.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class CalDavController : Controller
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    private const int MaxXmlBytes = 64 * 1024;

    private readonly CalDavService _service;

    public CalDavController(HomeCloudStore store, IUserService users, OrchardAccountService accounts)
    {
        // Keine Startup-Änderung für den Fachdienst erforderlich: Store, IUserService
        // und der Kontoprüfdienst werden scoped von OrchardCore bereitgestellt.
        _service = new CalDavService(store, users, accounts);
    }

    [AcceptVerbs("OPTIONS")]
    [Route("/dav/{*path}")]
    [Route("/.well-known/caldav")]
    public IActionResult Options()
    {
        NoStore();
        Response.Headers["DAV"] = "1, 3, calendar-access";
        Response.Headers.Allow = "GET, HEAD, PROPFIND, REPORT, PUT, DELETE, OPTIONS";
        return Ok();
    }

    [AcceptVerbs("GET", "HEAD", "PROPFIND")]
    [Route("/.well-known/caldav")]
    public IActionResult WellKnown()
    {
        NoStore();
        Response.Headers.Location = WithPathBase("/dav/");
        return StatusCode(StatusCodes.Status301MovedPermanently);
    }

    [AcceptVerbs("GET", "HEAD", "PROPFIND")]
    [Route("/dav/")]
    public async Task<IActionResult> Root(CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (IsPropFind)
        {
            var (request, error) = await ReadPropFindAsync(cancellationToken);
            if (error is not null) return error;
            return RootPropFind(user, request!);
        }
        return Redirect(CollectionHref(user));
    }

    [AcceptVerbs("GET", "HEAD", "PROPFIND")]
    [Route("/dav/{userId}/")]
    public async Task<IActionResult> Principal(string userId, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (IsPropFind)
        {
            var (request, error) = await ReadPropFindAsync(cancellationToken);
            if (error is not null) return error;
            return PrincipalPropFind(user, request!);
        }
        return Redirect(CollectionHref(user));
    }

    [AcceptVerbs("GET", "HEAD", "PROPFIND")]
    [Route("/dav/{userId}/kalender/")]
    public async Task<IActionResult> CalendarHome(string userId, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (IsPropFind)
        {
            var (request, error) = await ReadPropFindAsync(cancellationToken);
            if (error is not null) return error;
            return CalendarHomePropFind(user, request!);
        }
        return Redirect(CollectionHref(user));
    }

    [AcceptVerbs("GET", "HEAD", "PROPFIND", "REPORT")]
    [Route("/dav/{userId}/kalender/termine/")]
    public async Task<IActionResult> Collection(string userId, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (Request.Method.Equals("REPORT", StringComparison.OrdinalIgnoreCase))
        {
            return await ReportAsync(user, cancellationToken);
        }
        if (IsPropFind)
        {
            var (request, error) = await ReadPropFindAsync(cancellationToken);
            if (error is not null) return error;
            return await CollectionPropFindAsync(user, request!, cancellationToken);
        }
        return await ExportAsync(user, cancellationToken);
    }

    [AcceptVerbs("GET", "HEAD", "PROPFIND")]
    [Route("/dav/termine.ics")]
    public async Task<IActionResult> Subscription(CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (IsPropFind)
        {
            var (request, error) = await ReadPropFindAsync(cancellationToken);
            if (error is not null) return error;
            if (ReadDepth() != 0) return BadRequest("PROPFIND auf dem Export erfordert Depth: 0.");
            var ical = await _service.ExportAsync(user.Id, cancellationToken);
            var etag = CalDavService.HashToken(ical);
            var properties = TextProperties(ical, etag);
            return Xml(MultiStatus(PropfindResponse(SubscriptionHref(), properties, request!)));
        }
        return await ExportAsync(user, cancellationToken);
    }

    [AcceptVerbs("GET", "HEAD")]
    [Route("/dav/{userId}/kalender/termine/{filename}.ics")]
    public async Task<IActionResult> EventGet(string userId, string filename, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (!TryRouteFileName(filename, out var normalized)) return BadRequest("Ungültiger Dateiname.");
        var calendarEvent = await _service.GetEventAsync(user.Id, normalized, cancellationToken);
        if (calendarEvent is null) return NotFound();
        var precondition = CalDavService.CheckReadPreconditions(
            calendarEvent.Etag, Header("If-Match"), Header("If-None-Match"));
        if (precondition == CalDavReadPrecondition.Invalid) return BadRequest("Ungültiger ETag-Header.");
        if (precondition == CalDavReadPrecondition.Failed) return StatusCode(StatusCodes.Status412PreconditionFailed);
        if (precondition == CalDavReadPrecondition.NotModified)
        {
            Response.Headers.ETag = CalDavService.QuoteEtag(calendarEvent.Etag);
            return StatusCode(StatusCodes.Status304NotModified);
        }
        return CalendarText(EventICal(calendarEvent), calendarEvent.Etag);
    }

    [AcceptVerbs("PROPFIND")]
    [Route("/dav/{userId}/kalender/termine/{filename}.ics")]
    public async Task<IActionResult> EventPropFind(string userId, string filename, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (!TryRouteFileName(filename, out var normalized)) return BadRequest("Ungültiger Dateiname.");
        var (request, error) = await ReadPropFindAsync(cancellationToken);
        if (error is not null) return error;
        if (ReadDepth() != 0) return BadRequest("PROPFIND auf einer Termin-Ressource erfordert Depth: 0.");
        var calendarEvent = await _service.GetEventAsync(user.Id, normalized, cancellationToken);
        if (calendarEvent is null) return NotFound();
        return Xml(MultiStatus(PropfindResponse(
            EventHref(user, calendarEvent.Name), EventProperties(calendarEvent), request!)));
    }

    [HttpPut("/dav/{userId}/kalender/termine/{filename}.ics")]
    public async Task<IActionResult> EventPut(string userId, string filename, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (!TryRouteFileName(filename, out var normalized)) return BadRequest("Ungültiger Dateiname.");
        if (!SupportedCalendarContentType()) return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        var body = await ReadBodyAsync(CalDavService.MaxICalendarBytes, cancellationToken);
        if (body.TooLarge) return PayloadTooLarge();
        if (body.Data is null) return BadRequest("Der Request-Body konnte nicht gelesen werden.");

        CalDavCalendar calendar;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(body.Data);
            calendar = CalDavService.ParseICalendar(text);
        }
        catch (DecoderFallbackException)
        {
            return BadRequest("Der iCalendar-Inhalt ist kein gültiges UTF-8.");
        }
        catch (CalDavValidationException exception)
        {
            return BadRequest(exception.Message);
        }

        var result = await _service.PutEventAsync(
            user.Id, user.Name, normalized, calendar, Header("If-Match"), Header("If-None-Match"), cancellationToken);
        return MutationResult(result, user, normalized);
    }

    [HttpDelete("/dav/{userId}/kalender/termine/{filename}.ics")]
    public async Task<IActionResult> EventDelete(string userId, string filename, CancellationToken cancellationToken)
    {
        var user = await AuthenticateAsync(cancellationToken);
        if (user is null) return UnauthorizedResult();
        if (!IsCurrentUser(user, userId)) return NotFound();
        if (!TryRouteFileName(filename, out var normalized)) return BadRequest("Ungültiger Dateiname.");
        var result = await _service.DeleteEventAsync(
            user.Id, normalized, Header("If-Match"), Header("If-None-Match"), cancellationToken);
        return MutationResult(result, user, normalized);
    }

    private IActionResult RootPropFind(CalDavUser user, PropFindRequest request)
    {
        var depth = ReadDepth();
        if (depth is null) return BadRequest("Ungültiger Depth-Header.");
        var responses = new List<XElement>
        {
            PropfindResponse(RootHref(), RootProperties(user), request),
        };
        if (depth > 0)
        {
            responses.Add(PropfindResponse(PrincipalHref(user), PrincipalProperties(user), request));
            responses.Add(PropfindResponse(CalendarHomeHref(user), CalendarHomeProperties(user), request));
        }
        return Xml(MultiStatus(responses));
    }

    private IActionResult PrincipalPropFind(CalDavUser user, PropFindRequest request)
    {
        var depth = ReadDepth();
        if (depth is null) return BadRequest("Ungültiger Depth-Header.");
        var responses = new List<XElement>
        {
            PropfindResponse(PrincipalHref(user), PrincipalProperties(user), request),
        };
        if (depth > 0)
        {
            responses.Add(PropfindResponse(CalendarHomeHref(user), CalendarHomeProperties(user), request));
            responses.Add(PropfindResponse(CollectionHref(user), CollectionProperties(user), request));
        }
        return Xml(MultiStatus(responses));
    }

    private IActionResult CalendarHomePropFind(CalDavUser user, PropFindRequest request)
    {
        var depth = ReadDepth();
        if (depth is null) return BadRequest("Ungültiger Depth-Header.");
        var responses = new List<XElement>
        {
            PropfindResponse(CalendarHomeHref(user), CalendarHomeProperties(user), request),
        };
        if (depth > 0)
        {
            responses.Add(PropfindResponse(CollectionHref(user), CollectionProperties(user), request));
        }
        return Xml(MultiStatus(responses));
    }

    private async Task<IActionResult> CollectionPropFindAsync(
        CalDavUser user, PropFindRequest request, CancellationToken cancellationToken)
    {
        var depth = ReadDepth();
        if (depth is null) return BadRequest("Ungültiger Depth-Header.");
        var responses = new List<XElement>
        {
            PropfindResponse(CollectionHref(user), CollectionProperties(user), request),
        };
        if (depth > 0)
        {
            foreach (var calendarEvent in await _service.ListEventsAsync(user.Id, cancellationToken))
            {
                responses.Add(PropfindResponse(
                    EventHref(user, calendarEvent.Name), EventProperties(calendarEvent), request));
            }
        }
        return Xml(MultiStatus(responses));
    }

    private async Task<IActionResult> ReportAsync(CalDavUser user, CancellationToken cancellationToken)
    {
        var (request, error) = await ReadReportAsync(cancellationToken);
        if (error is not null) return error;
        var events = await _service.ListEventsAsync(user.Id, cancellationToken);
        IEnumerable<CalendarEvent> selected;
        if (request!.MultiGet)
        {
            var byName = events.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var selectedEvents = new List<CalendarEvent>();
            foreach (var href in request.Hrefs)
            {
                if (!TryEventHref(href, user, out var fileName)) continue;
                if (byName.TryGetValue(fileName, out var calendarEvent)) selectedEvents.Add(calendarEvent);
            }
            selected = selectedEvents;
        }
        else if (!request.HasTimeRange || request.Start is null && request.End is null)
        {
            selected = events;
        }
        else
        {
            var rangeStart = request.Start ?? new DateTimeOffset(2, 1, 2, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = request.End ?? DateTimeOffset.UtcNow.AddYears(10);
            if (rangeEnd <= rangeStart) return BadRequest("time-range start muss vor end liegen.");
            var matching = CalendarDocumentService.ExpandEvents(events, rangeStart, rangeEnd)
                .Select(item => item.EventId).ToHashSet();
            selected = events.Where(calendarEvent => matching.Contains(calendarEvent.Id));
        }

        var responses = selected.Select(calendarEvent => PropfindResponse(
            EventHref(user, calendarEvent.Name), EventProperties(calendarEvent), request.Properties)).ToList();
        return Xml(MultiStatus(responses));
    }

    private bool TryEventHref(string href, CalDavUser user, out string fileName)
    {
        fileName = "";
        try
        {
            var path = Uri.TryCreate(href, UriKind.Absolute, out var absolute)
                ? absolute.AbsolutePath
                : href.Split('?', '#')[0];
            var pathBase = Request.PathBase.Value?.TrimEnd('/') ?? "";
            if (pathBase.Length > 0)
            {
                if (!path.StartsWith(pathBase, StringComparison.Ordinal)) return false;
                path = path[pathBase.Length..];
            }
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 5 || segments[0] != "dav" || segments[2] != "kalender" ||
                segments[3] != "termine") return false;
            if (!string.Equals(Uri.UnescapeDataString(segments[1]), user.Id, StringComparison.Ordinal)) return false;
            var name = Uri.UnescapeDataString(segments[4]);
            if (!name.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ||
                !CalDavService.TryNormalizeFileName(name, out fileName)) return false;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private async Task<IActionResult> ExportAsync(CalDavUser user, CancellationToken cancellationToken)
    {
        var ical = await _service.ExportAsync(user.Id, cancellationToken);
        var etag = CalDavService.HashToken(ical);
        var precondition = CalDavService.CheckReadPreconditions(
            etag, Header("If-Match"), Header("If-None-Match"));
        if (precondition == CalDavReadPrecondition.Invalid) return BadRequest("Ungültiger ETag-Header.");
        if (precondition == CalDavReadPrecondition.Failed) return StatusCode(StatusCodes.Status412PreconditionFailed);
        if (precondition == CalDavReadPrecondition.NotModified)
        {
            NoStore();
            Response.Headers.ETag = CalDavService.QuoteEtag(etag);
            return StatusCode(StatusCodes.Status304NotModified);
        }
        return CalendarText(ical, etag);
    }

    private IActionResult MutationResult(CalDavMutationResult result, CalDavUser user, string fileName)
    {
        NoStore();
        switch (result.Status)
        {
            case CalDavMutationStatus.Created:
                Response.Headers.ETag = CalDavService.QuoteEtag(result.Event?.Etag);
                Response.Headers.Location = EventHref(user, fileName);
                return StatusCode(StatusCodes.Status201Created);
            case CalDavMutationStatus.Updated:
                Response.Headers.ETag = CalDavService.QuoteEtag(result.Event?.Etag);
                return StatusCode(StatusCodes.Status204NoContent);
            case CalDavMutationStatus.Deleted:
                return StatusCode(StatusCodes.Status204NoContent);
            case CalDavMutationStatus.NotFound:
                return NotFound();
            case CalDavMutationStatus.PreconditionFailed:
                return StatusCode(StatusCodes.Status412PreconditionFailed);
            case CalDavMutationStatus.PreconditionRequired:
                return StatusCode(428);
            case CalDavMutationStatus.InvalidPrecondition:
                return BadRequest("Ungültiger If-Match-/If-None-Match-Header.");
            case CalDavMutationStatus.UidConflict:
                return Conflict("Die UID ist bereits für einen anderen Termin verwendet.");
            default:
                return StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private IActionResult CalendarText(string ical, string etag)
    {
        NoStore();
        Response.Headers.ETag = CalDavService.QuoteEtag(etag);
        return new FileContentResult(Encoding.UTF8.GetBytes(ical), "text/calendar; charset=utf-8");
    }

    private List<XElement> TextProperties(string ical, string etag) => new()
    {
        new XElement(Dav + "resourcetype"),
        new XElement(Dav + "getetag", CalDavService.QuoteEtag(etag)),
        new XElement(Dav + "getcontentlength", Encoding.UTF8.GetByteCount(ical).ToString(CultureInfo.InvariantCulture)),
        new XElement(Dav + "getcontenttype", "text/calendar; charset=utf-8"),
        new XElement(CalDav + "calendar-data", ical),
    };

    private static string EventICal(CalendarEvent calendarEvent)
    {
        if (!string.IsNullOrWhiteSpace(calendarEvent.ICal))
        {
            try
            {
                return CalDavService.ParseICalendar(calendarEvent.ICal).ICal;
            }
            catch (CalDavValidationException)
            {
                // Fallback für ältere, nicht mehr vollständig valide Dashboard-Einträge.
            }
        }
        return CalDavService.Export(new[] { calendarEvent });
    }

    private List<XElement> EventProperties(CalendarEvent calendarEvent)
    {
        var properties = TextProperties(EventICal(calendarEvent), calendarEvent.Etag);
        properties.Add(new XElement(Dav + "getlastmodified",
            calendarEvent.UpdatedAt.UtcDateTime.ToString("R", CultureInfo.InvariantCulture)));
        return properties;
    }

    private List<XElement> RootProperties(CalDavUser user) => new()
    {
        new XElement(Dav + "resourcetype", new XElement(Dav + "collection")),
        new XElement(Dav + "displayname", "HomeCloud CalDAV"),
        new XElement(Dav + "current-user-principal",
            new XElement(Dav + "href", PrincipalHref(user))),
        new XElement(CalDav + "calendar-home-set",
            new XElement(Dav + "href", CalendarHomeHref(user))),
    };

    private List<XElement> PrincipalProperties(CalDavUser user) => new()
    {
        new XElement(Dav + "resourcetype", new XElement(Dav + "principal")),
        new XElement(Dav + "displayname", user.Name),
        new XElement(Dav + "current-user-principal",
            new XElement(Dav + "href", PrincipalHref(user))),
        new XElement(CalDav + "calendar-home-set",
            new XElement(Dav + "href", CalendarHomeHref(user))),
    };

    private List<XElement> CalendarHomeProperties(CalDavUser user) => new()
    {
        new XElement(Dav + "resourcetype", new XElement(Dav + "collection")),
        new XElement(Dav + "displayname", "Kalender"),
        new XElement(Dav + "current-user-principal",
            new XElement(Dav + "href", PrincipalHref(user))),
        new XElement(CalDav + "calendar-home-set",
            new XElement(Dav + "href", CalendarHomeHref(user))),
        SupportedComponents(),
    };

    private List<XElement> CollectionProperties(CalDavUser user) => new()
    {
        new XElement(Dav + "resourcetype",
            new XElement(Dav + "collection"), new XElement(CalDav + "calendar")),
        new XElement(Dav + "displayname", "Termine"),
        new XElement(Dav + "current-user-principal",
            new XElement(Dav + "href", PrincipalHref(user))),
        new XElement(CalDav + "calendar-description", "HomeCloud-Termine"),
        new XElement(CalDav + "max-resource-size", CalDavService.MaxICalendarBytes.ToString(CultureInfo.InvariantCulture)),
        SupportedComponents(),
    };

    private static XElement SupportedComponents() => new(CalDav + "supported-calendar-component-set",
        new XElement(CalDav + "comp", new XAttribute("name", "VEVENT")));

    private XElement PropfindResponse(string href, IEnumerable<XElement> properties, PropFindRequest request)
    {
        var available = properties.ToList();
        var response = new XElement(Dav + "response", new XElement(Dav + "href", href));
        if (request.PropName)
        {
            response.Add(PropStat(available.Select(property => new XElement(property.Name)), "HTTP/1.1 200 OK"));
            return response;
        }

        var selected = request.AllProp
            ? available
            : available.Where(property => request.Requested.Contains(property.Name)).ToList();
        response.Add(PropStat(selected, "HTTP/1.1 200 OK"));
        if (!request.AllProp)
        {
            var missing = request.Requested
                .Where(name => available.All(property => property.Name != name))
                .Select(name => new XElement(name))
                .ToList();
            if (missing.Count > 0) response.Add(PropStat(missing, "HTTP/1.1 404 Not Found"));
        }
        return response;
    }

    private static XElement PropStat(IEnumerable<XElement> properties, string status) => new(
        Dav + "propstat",
        new XElement(Dav + "prop", properties),
        new XElement(Dav + "status", status));

    private static XDocument MultiStatus(XElement response) => MultiStatus(new[] { response });

    private static XDocument MultiStatus(IEnumerable<XElement> responses) => new(
        new XDeclaration("1.0", "utf-8", null),
        new XElement(Dav + "multistatus", responses));

    private IActionResult Xml(XDocument document)
    {
        NoStore();
        Response.Headers["DAV"] = "1, 3, calendar-access";
        Response.StatusCode = StatusCodes.Status207MultiStatus;
        return new FileContentResult(
            Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting)),
            "application/xml; charset=utf-8");
    }

    private async Task<CalDavUser?> AuthenticateAsync(CancellationToken cancellationToken)
    {
        NoStore();
        return await _service.AuthenticateAsync(Header("Authorization"), cancellationToken);
    }

    private IActionResult UnauthorizedResult()
    {
        NoStore();
        Response.Headers.WWWAuthenticate = "Basic realm=\"HomeCloud CalDAV\", charset=\"UTF-8\"";
        return StatusCode(StatusCodes.Status401Unauthorized);
    }

    private string? Header(string name) =>
        Request.Headers.TryGetValue(name, out var values) && values.Count > 0 ? values.ToString() : null;

    private bool IsPropFind => Request.Method.Equals("PROPFIND", StringComparison.OrdinalIgnoreCase);

    private static bool IsCurrentUser(CalDavUser user, string userId) =>
        string.Equals(user.Id, userId, StringComparison.Ordinal);

    private static bool TryRouteFileName(string? value, out string fileName)
    {
        fileName = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        // Der Route-Parameter enthält das finale .ics nicht (z. B. a.ics -> a).
        return CalDavService.TryNormalizeFileName(value + ".ics", out fileName);
    }

    private int? ReadDepth()
    {
        var value = Header("Depth")?.Trim();
        if (value is null || value == "0") return 0;
        if (value == "1") return 1;
        return value.Equals("infinity", StringComparison.OrdinalIgnoreCase) ? 2 : null;
    }

    private bool SupportedCalendarContentType()
    {
        if (string.IsNullOrWhiteSpace(Request.ContentType)) return true;
        var mediaType = Request.ContentType.Split(';')[0].Trim();
        return mediaType.Equals("text/calendar", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/ics", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<BodyReadResult> ReadBodyAsync(int maximumBytes, CancellationToken cancellationToken)
    {
        if (Request.ContentLength > maximumBytes) return new BodyReadResult(null, true);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await Request.Body.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (read > maximumBytes - memory.Length) return new BodyReadResult(null, true);
            memory.Write(buffer, 0, read);
        }
        return new BodyReadResult(memory.ToArray(), false);
    }

    private async Task<(PropFindRequest? Request, IActionResult? Error)> ReadPropFindAsync(
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(MaxXmlBytes, cancellationToken);
        if (body.TooLarge) return (null, PayloadTooLarge());
        if (body.Data is null) return (null, BadRequest("Der XML-Body konnte nicht gelesen werden."));
        if (body.Data.Length == 0) return (new PropFindRequest(true, false, new HashSet<XName>()), null);
        try
        {
            return (ParsePropFind(body.Data), null);
        }
        catch (Exception exception) when (exception is XmlException or CalDavValidationException or InvalidOperationException or DecoderFallbackException)
        {
            return (null, BadRequest("Ungültiger PROPFIND-Body: " + exception.Message));
        }
    }

    private async Task<(ReportRequest? Request, IActionResult? Error)> ReadReportAsync(
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(MaxXmlBytes, cancellationToken);
        if (body.TooLarge) return (null, PayloadTooLarge());
        if (body.Data is null || body.Data.Length == 0)
        {
            return (null, BadRequest("Ein REPORT-Body ist erforderlich."));
        }
        try
        {
            return (ParseReport(body.Data), null);
        }
        catch (Exception exception) when (exception is XmlException or CalDavValidationException or InvalidOperationException or DecoderFallbackException)
        {
            return (null, BadRequest("Ungültiger REPORT-Body: " + exception.Message));
        }
    }

    private static PropFindRequest ParsePropFind(byte[] data)
    {
        var root = ParseXml(data).Root;
        if (root?.Name != Dav + "propfind") throw new CalDavValidationException("propfind erwartet.");
        var prop = root.Element(Dav + "prop");
        if (prop is not null)
        {
            if (root.Element(Dav + "allprop") is not null || root.Element(Dav + "propname") is not null)
            {
                throw new CalDavValidationException("Mehrere PROPFIND-Modi angegeben.");
            }
            var names = prop.Elements().Select(element => element.Name).ToHashSet();
            return new PropFindRequest(false, false, names);
        }
        if (root.Element(Dav + "allprop") is not null)
        {
            return new PropFindRequest(true, false, new HashSet<XName>());
        }
        if (root.Element(Dav + "propname") is not null)
        {
            return new PropFindRequest(false, true, new HashSet<XName>());
        }
        throw new CalDavValidationException("prop, allprop oder propname erwartet.");
    }

    private static ReportRequest ParseReport(byte[] data)
    {
        var root = ParseXml(data).Root;
        if (root is null || (root.Name != CalDav + "calendar-multiget" && root.Name != CalDav + "calendar-query"))
        {
            throw new CalDavValidationException("calendar-query oder calendar-multiget erwartet.");
        }

        var properties = ParseReportProperties(root);
        if (root.Name == CalDav + "calendar-multiget")
        {
            return new ReportRequest(true, root.Elements(Dav + "href").Select(element => element.Value).ToList(),
                false, null, null, properties);
        }
        if (root.Descendants(CalDav + "text-match").Any() ||
            root.Descendants(CalDav + "param-filter").Any() ||
            root.Descendants(CalDav + "attr-filter").Any() ||
            root.Descendants(CalDav + "is-not-defined").Any() ||
            root.Descendants(CalDav + "comp-filter").Any(filter =>
                !string.Equals((string?)filter.Attribute("name"), "VCALENDAR", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals((string?)filter.Attribute("name"), "VEVENT", StringComparison.OrdinalIgnoreCase)))
        {
            throw new CalDavValidationException("Nur VCALENDAR/VEVENT-Filter und time-range werden unterstützt.");
        }

        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        var ranges = root.Descendants(CalDav + "time-range").Take(2).ToList();
        if (ranges.Count > 1)
        {
            throw new CalDavValidationException("Nur ein time-range-Filter ist zulässig.");
        }
        var range = ranges.FirstOrDefault();
        if (range is not null)
        {
            start = ParseReportDate((string?)range.Attribute("start"));
            end = ParseReportDate((string?)range.Attribute("end"));
            if (start is null && end is null)
            {
                throw new CalDavValidationException("time-range benötigt start oder end.");
            }
            if (start is not null && end is not null && start >= end)
            {
                throw new CalDavValidationException("time-range start muss vor end liegen.");
            }
        }
        return new ReportRequest(false, Array.Empty<string>(), ranges.Count > 0, start, end, properties);
    }

    private static PropFindRequest ParseReportProperties(XElement root)
    {
        var prop = root.Element(Dav + "prop");
        if (prop is not null)
        {
            if (root.Element(Dav + "allprop") is not null || root.Element(Dav + "propname") is not null)
            {
                throw new CalDavValidationException("Mehrere REPORT-Property-Modi angegeben.");
            }
            var names = prop.Elements().Select(element => element.Name).ToHashSet();
            return new PropFindRequest(false, false, names);
        }
        if (root.Element(Dav + "allprop") is not null)
        {
            return new PropFindRequest(true, false, new HashSet<XName>());
        }
        throw new CalDavValidationException("REPORT benötigt prop oder allprop.");
    }

    private static DateTimeOffset? ParseReportDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var calendarDate))
        {
            return calendarDate;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var isoDate))
        {
            return isoDate;
        }
        throw new CalDavValidationException("Ungültiges time-range-Datum.");
    }

    private static XDocument ParseXml(byte[] data)
    {
        var text = new UTF8Encoding(false, true).GetString(data);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        using var stringReader = new StringReader(text);
        using var reader = XmlReader.Create(stringReader, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        });
        return XDocument.Load(reader);
    }

    private IActionResult PayloadTooLarge() => StatusCode(StatusCodes.Status413RequestEntityTooLarge);

    private string RootHref() => WithPathBase("/dav/");
    private string SubscriptionHref() => WithPathBase("/dav/termine.ics");

    private string PrincipalHref(CalDavUser user) =>
        WithPathBase($"/dav/{Uri.EscapeDataString(user.Id)}/");

    private string CalendarHomeHref(CalDavUser user) =>
        WithPathBase($"/dav/{Uri.EscapeDataString(user.Id)}/kalender/");

    private string CollectionHref(CalDavUser user) =>
        WithPathBase($"/dav/{Uri.EscapeDataString(user.Id)}/kalender/termine/");

    private string EventHref(CalDavUser user, string fileName) =>
        WithPathBase($"/dav/{Uri.EscapeDataString(user.Id)}/kalender/termine/{Uri.EscapeDataString(fileName)}");

    private string WithPathBase(string path)
    {
        var pathBase = Request.PathBase.Value?.TrimEnd('/');
        return (string.IsNullOrEmpty(pathBase) ? "" : pathBase) + path;
    }

    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Expires = "0";
    }

    private sealed record PropFindRequest(bool AllProp, bool PropName, HashSet<XName> Requested);
    private sealed record ReportRequest(
        bool MultiGet, IReadOnlyList<string> Hrefs, bool HasTimeRange, DateTimeOffset? Start, DateTimeOffset? End,
        PropFindRequest Properties);
    private sealed record BodyReadResult(byte[]? Data, bool TooLarge);
}
