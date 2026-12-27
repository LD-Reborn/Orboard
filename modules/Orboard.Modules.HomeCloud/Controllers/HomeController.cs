using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Orboard.Modules.HomeCloud.Data;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Controllers;

[Route("homecloud")]
[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class HomeController(HomeCloudStore store, DashboardService dashboard, IAntiforgery antiforgery,
    IWeatherService weather, MarkdownService markdown, IHttpClientFactory httpClientFactory,
    IAuthenticationSchemeProvider authenticationSchemes, ISchoolHolidayService schoolHolidayService,
    SystemMetricsService systemMetrics, IFileService fileService) : Controller
{
    private const int MaxLayoutBytes = 1024 * 1024;
    private const int MaxLayoutRow = 1000;
    private static readonly JsonSerializerOptions LayoutJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
    private static readonly Regex TaskLinePrefix = new(
        @"^\s*(?:>\s*)*(?:[-*+]|\d+[.)])\s+$",
        RegexOptions.CultureInvariant);

    [HttpPost("/logout")]
    public async Task<IActionResult> Logout()
    {
        // Zuerst die lokale OrchardCore-Session sicher entfernen. Bei einer
        // konfigurierten OIDC-Scheme wird anschließend der IdP-Logout eingeleitet.
        await HttpContext.SignOutAsync();
        if (await authenticationSchemes.GetSchemeAsync(OpenIdConnectDefaults.AuthenticationScheme) is not null)
        {
            await HttpContext.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties
            {
                RedirectUri = "/Login",
            });

            // Der OIDC-Handler setzt bei einem End-Session-Redirect selbst Status
            // und Location. Ein zusätzliches RedirectResult würde dieses überschreiben.
            if (Response.Headers.Location.Count > 0)
            {
                return new EmptyResult();
            }
        }

        return Redirect("/Login");
    }

    [HttpGet("")]
    public Task<IActionResult> Index() => DashboardAsync(edit: false);

    [HttpGet("edit")]
    public Task<IActionResult> Edit() => DashboardAsync(edit: true);

    [HttpGet("/w/{id:long}")]
    public async Task<IActionResult> Widget(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return PartialView("Widgets/Widget", await BuildWidgetAsync(instance, user, edit: false, cancellationToken));
    }

    [HttpPost("/w/{id:long}/remove")]
    public async Task<IActionResult> RemoveWidget(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }

        foreach (var link in await store.ListAsync<LinkItem>(user.Id, HomeCloudKinds.Link, cancellationToken))
        {
            if (link.InstanceId == id)
            {
                await store.DeleteAsync(link.Id, user.Id, HomeCloudKinds.Link, cancellationToken);
            }
        }
        foreach (var device in await store.ListAsync<WolDevice>(user.Id, HomeCloudKinds.WolDevice, cancellationToken))
        {
            if (device.InstanceId == id)
            {
                await store.DeleteAsync(device.Id, user.Id, HomeCloudKinds.WolDevice, cancellationToken);
            }
        }
        await store.DeleteAsync(id, user.Id, HomeCloudKinds.Widget, cancellationToken);
        return RedirectToAction(nameof(Index));
    }

    [HttpPut("/api/layout")]
    public async Task<IActionResult> SaveLayout(CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var body = await ReadLimitedBodyAsync(Request.Body, MaxLayoutBytes, cancellationToken);
        if (body is null)
        {
            return BadRequest("Ungültiges Layout: Der Body ist größer als 1 MiB.");
        }

        List<LayoutItem>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<LayoutItem>>(body, LayoutJsonOptions);
        }
        catch (JsonException)
        {
            return BadRequest("Ungültiges Layout.");
        }

        if (items is null)
        {
            return BadRequest("Ungültiges Layout.");
        }

        foreach (var item in items)
        {
            if (item.X < 0 || item.X >= 12 || item.W < 1 || item.W > 12 ||
                (long)item.X + item.W > 12 || item.Y < 0 || item.Y >= MaxLayoutRow ||
                item.H < 1 || item.H > MaxLayoutRow || (long)item.Y + item.H > MaxLayoutRow)
            {
                return BadRequest($"Ungültige Position für Widget {item.Id}.");
            }
        }

        var result = await store.SaveLayoutAsync(user.Id, user.Name, items, cancellationToken);
        if (result == HomeCloudLayoutSaveResult.Saved)
        {
            return NoContent();
        }

        return Conflict(result == HomeCloudLayoutSaveResult.NotFound
            ? "Ein Widget gibt es nicht mehr. Bitte die Seite neu laden."
            : "Das Layout wurde zwischenzeitlich geändert. Bitte die Seite neu laden.");
    }

    [HttpPost("/api/widgets")]
    public async Task<IActionResult> AddWidget([FromForm] string type, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var definition = DashboardService.Definition(type);
        if (definition is null)
        {
            return BadRequest("Unbekanntes Widget.");
        }
        var instances = await store.ListAsync<WidgetInstance>(user.Id, HomeCloudKinds.Widget, cancellationToken);
        var (x, y) = DashboardService.FreeSpot(instances, definition.W, definition.H);
        var instance = new WidgetInstance
        {
            Type = definition.Type,
            X = x,
            Y = y,
            W = definition.W,
            H = definition.H,
            Config = definition.Config,
        };
        await store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget, cancellationToken: cancellationToken);
        return RedirectToAction(nameof(Edit));
    }

    // Notizen und Postit ---------------------------------------------------------

    [HttpGet("/w/{id:long}/notes/{noteId:long}")]
    [HttpGet("/w/{id:long}/postit/{noteId:long}")]
    public async Task<IActionResult> ShowNote(long id, long noteId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var note = await GetNoteAsync(noteId, user.Id, cancellationToken);
        if (instance is null || (note is null && !(instance.Type == "postit" && noteId == 0)))
        {
            return NotFound();
        }
        note ??= new Note { Title = "Postit" };
        return PartialView("Widgets/Note", await NoteViewModelAsync(instance, note, user, edit: false, cancellationToken));
    }

    [HttpGet("/w/{id:long}/notes/new")]
    public async Task<IActionResult> NewNote(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        return PartialView("Widgets/NoteForm", await NoteViewModelAsync(instance, new Note(), user, edit: true, cancellationToken));
    }

    [HttpGet("/w/{id:long}/notes/{noteId:long}/edit")]
    [HttpGet("/w/{id:long}/postit/{noteId:long}/edit")]
    public async Task<IActionResult> EditNote(long id, long noteId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var note = await GetNoteAsync(noteId, user.Id, cancellationToken);
        if (instance is null || (note is null && !(instance.Type == "postit" && noteId == 0)))
        {
            return NotFound();
        }
        note ??= new Note { Title = "Postit" };
        return PartialView("Widgets/NoteForm", await NoteViewModelAsync(instance, note, user, edit: true, cancellationToken));
    }

    [HttpPost("/w/{id:long}/notes")]
    [HttpPost("/w/{id:long}/postit")]
    public async Task<IActionResult> CreateNote(long id, [FromForm] NoteInput input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        input.Title = input.Title?.Trim() ?? "";
        input.Body = input.Body?.Replace("\r\n", "\n") ?? "";
        var postit = instance.Type == "postit";
        var note = new Note
        {
            Title = postit ? "Postit" : NoteTitle(input),
            Body = input.Body,
            Pinned = input.Pinned,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        note.BaseVersion = NoteBase(note);
        var once = postit || string.Equals(note.Title, "Postit", StringComparison.OrdinalIgnoreCase);
        var saved = await store.CreateNoteAsync(note, user.Id, user.Name, once, cancellationToken);
        if (saved is null)
        {
            return Conflict("Die Postit-Notiz existiert bereits.");
        }
        return NoteSavedResult(id, saved, postit);
    }

    [HttpPut("/w/{id:long}/notes/{noteId:long}")]
    [HttpPut("/w/{id:long}/postit/{noteId:long}")]
    public async Task<IActionResult> UpdateNote(long id, long noteId, [FromForm] NoteInput input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var note = await GetNoteAsync(noteId, user.Id, cancellationToken);
        if (instance is null || note is null)
        {
            return NotFound();
        }
        input.Title = input.Title?.Trim() ?? "";
        input.Body = input.Body?.Replace("\r\n", "\n") ?? "";
        if (string.IsNullOrWhiteSpace(input.Base) ||
            !string.Equals(input.Base, note.BaseVersion, StringComparison.Ordinal))
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        note.Title = instance.Type == "postit" ? "Postit" : NoteTitle(input);
        note.Body = input.Body;
        note.Pinned = input.Pinned;
        note.UpdatedAt = DateTimeOffset.UtcNow;
        note.BaseVersion = NoteBase(note);
        await store.SaveAsync(note, user.Id, user.Name, HomeCloudKinds.Note, cancellationToken: cancellationToken);
        return NoteSavedResult(id, note, instance.Type == "postit");
    }

    [HttpPut("/w/{id:long}/notes/{noteId:long}/pin")]
    public async Task<IActionResult> PinNote(long id, long noteId, [FromForm] bool pinned, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var note = await GetNoteAsync(noteId, user.Id, cancellationToken);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (note is null || instance is null || instance.Type != "notes")
        {
            return NotFound();
        }
        note.Pinned = pinned;
        await store.SaveAsync(note, user.Id, user.Name, HomeCloudKinds.Note, cancellationToken: cancellationToken);
        return Ok();
    }

    [HttpPut("/w/{id:long}/notes/{noteId:long}/task")]
    [HttpPut("/w/{id:long}/postit/{noteId:long}/task")]
    public async Task<IActionResult> ToggleTask(long id, long noteId, [FromForm] int task,
        [FromForm] string @checked, [FromForm(Name = "base")] string baseVersion,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var note = await GetNoteAsync(noteId, user.Id, cancellationToken);
        if (instance is null || note is null)
        {
            return NotFound();
        }
        if (task < 0)
        {
            return Conflict("Die Aufgabe wurde nicht gefunden.");
        }
        if (string.IsNullOrWhiteSpace(baseVersion) ||
            !string.Equals(baseVersion, note.BaseVersion, StringComparison.Ordinal))
        {
            return Conflict("Die Notiz wurde inzwischen woanders geändert.");
        }
        var check = @checked is "1" or "true" or "True";
        var lines = note.Body.Replace("\r\n", "\n").Split('\n').ToList();
        var current = -1;
        string? fence = null;
        for (var lineNumber = 0; lineNumber < lines.Count; lineNumber++)
        {
            var line = lines[lineNumber];
            var trimmed = line.TrimStart();
            if (fence is null && (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")))
            {
                fence = trimmed[..3];
                continue;
            }
            if (fence is not null)
            {
                if (trimmed.StartsWith(fence))
                {
                    fence = null;
                }
                continue;
            }

            var open = line.IndexOf('[');
            var close = open >= 0 ? line.IndexOf(']', open + 1) : -1;
            if (open < 0 || close != open + 2 || line[open + 1] is not (' ' or 'x' or 'X') ||
                !TaskLinePrefix.IsMatch(line[..open]))
            {
                continue;
            }
            current++;
            if (current != task)
            {
                continue;
            }
            lines[lineNumber] = line[..(open + 1)] + (check ? "x" : " ") + line[close..];
            break;
        }
        if (current < task)
        {
            return Conflict("Die Aufgabe wurde nicht gefunden.");
        }
        NoteText.WithBody(note, string.Join("\n", lines));
        note.UpdatedAt = DateTimeOffset.UtcNow;
        note.BaseVersion = NoteBase(note);
        await store.SaveAsync(note, user.Id, user.Name, HomeCloudKinds.Note, cancellationToken: cancellationToken);
        return Json(new { id = note.Id, @base = note.BaseVersion });
    }

    [HttpDelete("/w/{id:long}/notes/{noteId:long}")]
    [HttpDelete("/w/{id:long}/postit/{noteId:long}")]
    public async Task<IActionResult> DeleteNote(long id, long noteId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null || instance.Type == "postit")
        {
            return NotFound();
        }
        var note = await GetNoteAsync(noteId, user.Id, cancellationToken);
        if (note is null)
        {
            return NotFound();
        }
        await store.DeleteAsync(note.Id, user.Id, HomeCloudKinds.Note, cancellationToken);
        return Ok();
    }

    // Links ----------------------------------------------------------------------

    [HttpGet("/w/{id:long}/links/edit")]
    public async Task<IActionResult> EditLinks(long id, CancellationToken cancellationToken) =>
        await WidgetPartialAsync(id, edit: true, cancellationToken);

    [HttpPost("/w/{id:long}/links")]
    public async Task<IActionResult> CreateLink(long id, [FromForm] LinkInput input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null || !ValidHttpUrl(input.Url))
        {
            return BadRequest("Bitte eine gültige HTTP/HTTPS-Adresse eingeben.");
        }
        var links = await store.ListAsync<LinkItem>(user.Id, HomeCloudKinds.Link, cancellationToken);
        var link = new LinkItem
        {
            InstanceId = id,
            Name = string.IsNullOrWhiteSpace(input.Name) ? input.Url : input.Name.Trim(),
            Url = input.Url.Trim(),
            Icon = input.Icon.Trim(),
            CheckStatus = input.CheckStatus,
            Sort = links.Count(item => item.InstanceId == id),
        };
        await store.SaveAsync(link, user.Id, user.Name, HomeCloudKinds.Link, cancellationToken: cancellationToken);
        return await WidgetPartialAsync(id, edit: true, cancellationToken);
    }

    [HttpPut("/w/{id:long}/links/{linkId:long}")]
    public async Task<IActionResult> UpdateLink(long id, long linkId, [FromForm] LinkInput input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var link = await GetEntityAsync<LinkItem>(linkId, user.Id, HomeCloudKinds.Link, cancellationToken);
        if (instance is null || link is null || link.InstanceId != id || !ValidHttpUrl(input.Url))
        {
            return NotFound();
        }
        link.Name = string.IsNullOrWhiteSpace(input.Name) ? input.Url : input.Name.Trim();
        link.Url = input.Url.Trim();
        link.Icon = input.Icon.Trim();
        link.CheckStatus = input.CheckStatus;
        await store.SaveAsync(link, user.Id, user.Name, HomeCloudKinds.Link, cancellationToken: cancellationToken);
        return await WidgetPartialAsync(id, edit: true, cancellationToken);
    }

    [HttpGet("/w/{id:long}/links/{linkId:long}/status")]
    public async Task<IActionResult> LinkStatus(long id, long linkId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var link = await GetEntityAsync<LinkItem>(linkId, user.Id, HomeCloudKinds.Link, cancellationToken);
        if (link is null || link.InstanceId != id || await GetInstanceAsync(id, user.Id, cancellationToken) is null)
        {
            return NotFound();
        }
        try
        {
            using var client = httpClientFactory.CreateClient("HomeCloudLinks");
            using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, link.Url), cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Json(new { online = response.IsSuccessStatusCode, status = (int)response.StatusCode });
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return Json(new { online = false, error = "Nicht erreichbar" });
        }
    }

    [HttpDelete("/w/{id:long}/links/{linkId:long}")]
    public async Task<IActionResult> DeleteLink(long id, long linkId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var link = await GetEntityAsync<LinkItem>(linkId, user.Id, HomeCloudKinds.Link, cancellationToken);
        if (instance is null || link is null || link.InstanceId != id)
        {
            return NotFound();
        }
        await store.DeleteAsync(link.Id, user.Id, HomeCloudKinds.Link, cancellationToken);
        return await WidgetPartialAsync(id, edit: true, cancellationToken);
    }

    // Kalender -------------------------------------------------------------------

    [HttpGet("/w/{id:long}/calendar")]
    public async Task<IActionResult> Calendar(long id, CancellationToken cancellationToken)
    {
        DateOnly? day = null;
        DateOnly? month = null;
        var dayValue = Request.Query["day"].ToString();
        if (DateOnly.TryParseExact(dayValue, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsedDay) && parsedDay.Year is >= 1900 and <= 2200)
        {
            day = parsedDay;
        }
        else
        {
            var monthValue = Request.Query["month"].ToString();
            if (DateOnly.TryParseExact(monthValue + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsedMonth) && parsedMonth.Year is >= 1900 and <= 2200)
            {
                month = parsedMonth;
            }
        }
        return await WidgetPartialAsync(id, edit: false, cancellationToken, day, month);
    }

    [HttpGet("/w/{id:long}/calendar/new")]
    public async Task<IActionResult> NewEvent(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var day = ParseDay(Request.Query["day"].ToString()) ?? today;
        var hour = day == today ? Math.Min(now.Hour + 1, 23) : 9;
        var start = day.ToDateTime(new TimeOnly(hour, 0));
        var model = new WidgetViewModel
        {
            Instance = instance,
            Event = new CalendarEvent { StartsAt = start, EndsAt = start.AddHours(1) },
            Day = FormatDay(day),
        };
        return PartialView("Widgets/EventForm", model);
    }

    [HttpGet("/w/{id:long}/calendar/events/{eventId:long}")]
    public async Task<IActionResult> EditEvent(long id, long eventId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        var calendarEvent = await GetEntityAsync<CalendarEvent>(eventId, user.Id, HomeCloudKinds.Event, cancellationToken);
        if (instance is null || calendarEvent is null)
        {
            return NotFound();
        }
        var details = CalendarDocumentService.ReadDetails(calendarEvent);
        var requestedDay = ParseDay(Request.Query["day"].ToString());
        var day = requestedDay ?? DateOnly.FromDateTime(details.LocalStart);
        var occurrence = requestedDay is not null && !string.Equals(details.Recurrence, "never", StringComparison.Ordinal)
            ? Request.Query["key"].ToString()
            : null;
        if (string.IsNullOrWhiteSpace(occurrence)) occurrence = null;
        return PartialView("Widgets/EventForm", new WidgetViewModel
        {
            Instance = instance,
            Event = calendarEvent,
            EventDetails = details,
            Day = FormatDay(day),
            Occurrence = occurrence,
        });
    }

    [HttpPost("/w/{id:long}/calendar/events")]
    [HttpPut("/w/{id:long}/calendar/events/{eventId:long}")]
    public async Task<IActionResult> SaveEvent(long id, long? eventId, [FromForm] EventInput input, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        input.Title = input.Title?.Trim() ?? "";
        input.Location = input.Location?.Trim() ?? "";
        input.Description = input.Description?.Trim() ?? "";
        input.Repeat = string.IsNullOrWhiteSpace(input.Repeat) ? "never" : input.Repeat.Trim();
        input.RecurrenceRule = input.RecurrenceRule?.Trim() ?? "";
        if (instance is null || string.IsNullOrWhiteSpace(input.Title))
        {
            return BadRequest("Bitte einen Titel und gültige Termine eingeben.");
        }
        var calendarEvent = eventId is long idValue
            ? await GetEntityAsync<CalendarEvent>(idValue, user.Id, HomeCloudKinds.Event, cancellationToken)
            : new CalendarEvent();
        if (calendarEvent is null)
        {
            return NotFound();
        }
        if (eventId is not null && (string.IsNullOrEmpty(input.ETag) ||
                !string.Equals(input.ETag, calendarEvent.Etag, StringComparison.Ordinal)))
        {
            return Conflict("Der Termin wurde inzwischen von einem anderen Gerät geändert.");
        }
        var start = input.AllDay
            ? input.StartDate.Date
            : input.StartDate.Date.Add(input.StartTime.TimeOfDay);
        var end = input.AllDay
            ? input.EndDate.Date.AddDays(1)
            : input.EndDate.Date.Add(input.EndTime.TimeOfDay);
        if (end <= start)
        {
            return BadRequest("Das Ende muss nach dem Beginn liegen.");
        }
        if (string.IsNullOrWhiteSpace(calendarEvent.Name))
        {
            calendarEvent.Name = $"{Guid.NewGuid():N}.ics";
        }
        calendarEvent.Uid = string.IsNullOrWhiteSpace(calendarEvent.Uid) ? Guid.NewGuid().ToString() : calendarEvent.Uid;
        calendarEvent.Title = input.Title.Trim();
        calendarEvent.Location = input.Location.Trim();
        calendarEvent.Description = input.Description.Trim();
        calendarEvent.AllDay = input.AllDay;
        calendarEvent.Recurrence = input.Repeat;
        calendarEvent.RecurrenceRule = input.RecurrenceRule.Trim();
        calendarEvent.Until = input.Until;
        var ical = string.IsNullOrWhiteSpace(calendarEvent.ICal)
            ? CalendarService.CreateEvent(calendarEvent.Uid, input, start, end)
            : CalendarDocumentService.UpdateEvent(calendarEvent.ICal, input, start, end);
        calendarEvent.ICal = ical;
        CalendarDocumentService.ApplyDetails(calendarEvent, ical);
        calendarEvent.Etag = Guid.NewGuid().ToString("N");
        calendarEvent.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await store.SaveAsync(calendarEvent, user.Id, user.Name, HomeCloudKinds.Event, cancellationToken: cancellationToken);
            await store.CommitAsync(cancellationToken);
        }
        catch (YesSql.ConcurrencyException)
        {
            await store.ResetAsync();
            return Conflict("Der Termin wurde inzwischen von einem anderen Gerät geändert.");
        }
        catch (Exception exception) when (HomeCloudStore.IsUniqueViolation(exception))
        {
            await store.ResetAsync();
            return Conflict("Ein Termin mit diesem Dateinamen oder dieser UID existiert bereits.");
        }

        // Beim Bearbeiten einer einzelnen Occurrence soll die geöffnete
        // Tagesansicht erhalten bleiben. Bei einem neuen Termin ist der
        // tatsächlich gespeicherte Beginn der sinnvolle Zieltag.
        var selectedDay = eventId is not null ? ParseDay(input.Day) : null;
        return await WidgetPartialAsync(id, edit: false, cancellationToken,
            selectedDay ?? DateOnly.FromDateTime(start));
    }

    [HttpDelete("/w/{id:long}/calendar/events/{eventId:long}")]
    public async Task<IActionResult> DeleteEvent(long id, long eventId, [FromForm] string? etag,
        [FromForm] string? day, [FromQuery(Name = "day")] string? queryDay,
        [FromQuery(Name = "etag")] string? queryEtag, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var calendarEvent = await GetEntityAsync<CalendarEvent>(eventId, user.Id, HomeCloudKinds.Event, cancellationToken);
        if (calendarEvent is null || await GetInstanceAsync(id, user.Id, cancellationToken) is null)
        {
            return NotFound();
        }
        etag = !string.IsNullOrEmpty(etag) ? etag : queryEtag;
        if (string.IsNullOrEmpty(etag) || !string.Equals(etag, calendarEvent.Etag, StringComparison.Ordinal))
        {
            return Conflict("Der Termin wurde inzwischen von einem anderen Gerät geändert.");
        }
        try
        {
            await store.DeleteAsync(calendarEvent.Id, user.Id, HomeCloudKinds.Event, cancellationToken);
            await store.CommitAsync(cancellationToken);
        }
        catch (YesSql.ConcurrencyException)
        {
            await store.ResetAsync();
            return Conflict("Der Termin wurde inzwischen von einem anderen Gerät geändert.");
        }

        return await WidgetPartialAsync(id, edit: false, cancellationToken, ParseDay(day) ?? ParseDay(queryDay));
    }

    [HttpPost("/w/{id:long}/calendar/events/{eventId:long}/exclude")]
    public async Task<IActionResult> ExcludeEvent(long id, long eventId, [FromForm] string? etag,
        [FromForm] string? occurrence, [FromForm] string? day,
        [FromQuery(Name = "day")] string? queryDay, [FromQuery(Name = "key")] string? queryOccurrence,
        [FromQuery(Name = "etag")] string? queryEtag, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var calendarEvent = await GetEntityAsync<CalendarEvent>(eventId, user.Id, HomeCloudKinds.Event, cancellationToken);
        if (calendarEvent is null || await GetInstanceAsync(id, user.Id, cancellationToken) is null)
        {
            return NotFound();
        }
        etag = !string.IsNullOrEmpty(etag) ? etag : queryEtag;
        if (string.IsNullOrEmpty(etag) || !string.Equals(etag, calendarEvent.Etag, StringComparison.Ordinal))
        {
            return Conflict("Der Termin wurde inzwischen von einem anderen Gerät geändert.");
        }
        occurrence = !string.IsNullOrWhiteSpace(occurrence) ? occurrence : queryOccurrence;
        if (string.IsNullOrWhiteSpace(occurrence))
        {
            return BadRequest("Die Wiederholung fehlt.");
        }

        try
        {
            calendarEvent.ICal = CalendarDocumentService.ExcludeOccurrence(calendarEvent.ICal, occurrence);
            CalendarDocumentService.ApplyDetails(calendarEvent, calendarEvent.ICal);
        }
        catch (CalDavValidationException exception)
        {
            return BadRequest(exception.Message);
        }
        calendarEvent.Etag = Guid.NewGuid().ToString("N");
        calendarEvent.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await store.SaveAsync(calendarEvent, user.Id, user.Name, HomeCloudKinds.Event, cancellationToken: cancellationToken);
            await store.CommitAsync(cancellationToken);
        }
        catch (YesSql.ConcurrencyException)
        {
            await store.ResetAsync();
            return Conflict("Der Termin wurde inzwischen von einem anderen Gerät geändert.");
        }
        catch (Exception exception) when (HomeCloudStore.IsUniqueViolation(exception))
        {
            await store.ResetAsync();
            return Conflict("Ein Termin mit diesem Dateinamen oder dieser UID existiert bereits.");
        }

        return await WidgetPartialAsync(id, edit: false, cancellationToken, ParseDay(day) ?? ParseDay(queryDay));
    }

    [HttpGet("/w/{id:long}/calendar/export")]
    public async Task<IActionResult> ExportCalendar(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (await GetInstanceAsync(id, user.Id, cancellationToken) is null)
        {
            return NotFound();
        }
        var events = await store.ListAsync<CalendarEvent>(user.Id, HomeCloudKinds.Event, cancellationToken);
        var ical = CalDavService.Export(events);
        return File(Encoding.UTF8.GetBytes(ical), "text/calendar; charset=utf-8", "homecloud-termine.ics");
    }

    [HttpGet("/w/{id:long}/calendar/settings")]
    public async Task<IActionResult> CalendarSettings(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null || instance.Type != "calendar") return NotFound();
        return PartialView("Widgets/CalendarSettings", CalendarSettingsModel(instance));
    }

    [HttpPut("/w/{id:long}/calendar/settings")]
    [HttpPost("/w/{id:long}/calendar/settings")]
    public async Task<IActionResult> SaveCalendarSettings(long id, [FromForm] string? state,
        [FromForm] string? special, [FromForm] string? school, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null || instance.Type != "calendar") return NotFound();
        state = state?.Trim() ?? "";
        var normalizedState = "";
        if (state.Length > 0)
        {
            if (!GermanHolidayCalendar.TryParseState(state, out var parsedState)) return BadRequest("Unbekanntes Bundesland.");
            normalizedState = GermanHolidayCalendar.GetStateCode(parsedState)[3..];
        }
        instance.Config = JsonSerializer.Serialize(new
        {
            state = normalizedState,
            special = ReadCheckbox(special),
            school = ReadCheckbox(school),
        });
        await store.SaveAsync(instance, user.Id, user.Name, HomeCloudKinds.Widget, cancellationToken: cancellationToken);
        var model = CalendarSettingsModel(instance);
        model.Notice = "Einstellungen gespeichert.";
        return PartialView("Widgets/CalendarSettings", model);
    }

    [HttpPost("/w/{id:long}/calendar/import")]
    public async Task<IActionResult> ImportCalendar(long id, [FromForm] IFormFile? file,
        CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null || instance.Type != "calendar") return NotFound();
        if (file is null || file.Length == 0) return BadRequest("Bitte eine .ics-Datei bis 20 MB auswählen.");

        CalendarImportResult import;
        try
        {
            await using var stream = file.OpenReadStream();
            import = await ICalendarImporter.ImportResourcesAsync(stream, cancellationToken);
        }
        catch (CalendarImportException exception)
        {
            return BadRequest(exception.Message);
        }

        var existing = await store.ListAsync<CalendarEvent>(user.Id, HomeCloudKinds.Event, cancellationToken);
        var added = 0;
        var updated = 0;
        var skipped = import.Skipped;
        foreach (var resource in import.Resources)
        {
            try
            {
                var ical = resource.ICal;
                var calendarEvent = existing.FirstOrDefault(item =>
                    string.Equals(item.Uid, resource.Uid, StringComparison.Ordinal)) ?? new CalendarEvent
                    {
                        Name = $"{Guid.NewGuid():N}.ics",
                        Uid = resource.Uid,
                    };
                var isNew = calendarEvent.Id == 0;
                calendarEvent.ICal = ical;
                CalendarDocumentService.ApplyDetails(calendarEvent, ical);
                calendarEvent.Etag = Guid.NewGuid().ToString("N");
                calendarEvent.UpdatedAt = DateTimeOffset.UtcNow;
                await store.SaveAsync(calendarEvent, user.Id, user.Name, HomeCloudKinds.Event,
                    cancellationToken: cancellationToken);
                await store.CommitAsync(cancellationToken);
                if (isNew) added++;
                else updated++;
            }
            catch (YesSql.ConcurrencyException)
            {
                await store.ResetAsync();
                skipped++;
            }
            catch (Exception exception) when (HomeCloudStore.IsUniqueViolation(exception))
            {
                await store.ResetAsync();
                skipped++;
            }
            catch (Exception exception) when (exception is CalDavValidationException or CalendarImportException
                                           or ArgumentException or InvalidOperationException)
            {
                await store.ResetAsync();
                skipped++;
            }
        }
        var model = CalendarSettingsModel(instance);
        model.Notice = $"Import fertig: {added} neu, {updated} aktualisiert, {skipped} übersprungen.";
        Response.Headers.CacheControl = "no-store";
        return PartialView("Widgets/CalendarSettings", model);
    }

    [HttpGet("/w/{id:long}/calendar/devices")]
    public async Task<IActionResult> CalendarDevices(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        var model = await BuildWidgetAsync(instance, user, edit: true, cancellationToken);
        model.AppPasswords = await store.ListAsync<AppPassword>(user.Id, HomeCloudKinds.AppPassword, cancellationToken);
        model.Address = $"{Request.Scheme}://{Request.Host}/dav/";
        model.Subscription = $"{Request.Scheme}://{Request.Host}/dav/termine.ics";
        return PartialView("Widgets/CalendarDevices", model);
    }

    [HttpPost("/w/{id:long}/calendar/devices")]
    public async Task<IActionResult> AddCalendarDevice(long id, [FromForm] string name, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null || string.IsNullOrWhiteSpace(name))
        {
            return BadRequest("Bitte einen Gerätenamen eingeben.");
        }
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=');
        var access = new AppPassword { Name = name.Trim(), Hash = HashToken(secret) };
        await store.SaveAsync(access, user.Id, user.Name, HomeCloudKinds.AppPassword, HashToken(secret), cancellationToken);
        var model = await BuildWidgetAsync(instance, user, edit: true, cancellationToken);
        model.AppPasswords = await store.ListAsync<AppPassword>(user.Id, HomeCloudKinds.AppPassword, cancellationToken);
        model.NewPassword = secret;
        model.Address = $"{Request.Scheme}://{Request.Host}/dav/";
        model.Subscription = $"{Request.Scheme}://{Request.Host}/dav/termine.ics";
        return PartialView("Widgets/CalendarDevices", model);
    }

    [HttpDelete("/w/{id:long}/calendar/devices/{deviceId:long}")]
    public async Task<IActionResult> DeleteCalendarDevice(long id, long deviceId, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var device = await GetEntityAsync<AppPassword>(deviceId, user.Id, HomeCloudKinds.AppPassword, cancellationToken);
        if (device is null || await GetInstanceAsync(id, user.Id, cancellationToken) is null)
        {
            return NotFound();
        }
        await store.DeleteAsync(device.Id, user.Id, HomeCloudKinds.AppPassword, cancellationToken);
        return await CalendarDevices(id, cancellationToken);
    }

    // KI-Zugänge -----------------------------------------------------------------

    [HttpGet("/assistant")]
    public async Task<IActionResult> Assistant(CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        return View("Assistant", new WidgetViewModel
        {
            AssistantAccesses = await store.ListAsync<AssistantAccess>(user.Id, HomeCloudKinds.Assistant, cancellationToken),
        });
    }

    [HttpPost("/assistant")]
    public async Task<IActionResult> AddAssistant([FromForm] string name, [FromForm] int calendar, [FromForm] int notes, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest("Bitte einen Namen eingeben.");
        }
        if (calendar is < 0 or > 2 || notes is < 0 or > 2)
        {
            return BadRequest("Unbekanntes Recht.");
        }
        var secret = "homecloud_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=');
        var access = new AssistantAccess { Name = name.Trim(), Hash = HashToken(secret), Calendar = calendar, Notes = notes };
        await store.SaveAsync(access, user.Id, user.Name, HomeCloudKinds.Assistant, HashToken(secret), cancellationToken);
        var model = new WidgetViewModel
        {
            AssistantAccesses = await store.ListAsync<AssistantAccess>(user.Id, HomeCloudKinds.Assistant, cancellationToken),
            NewToken = secret,
        };
        return View("Assistant", model);
    }

    [HttpPut("/assistant/{id:long}")]
    public async Task<IActionResult> UpdateAssistant(long id, [FromForm] int calendar, [FromForm] int notes, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var access = await GetEntityAsync<AssistantAccess>(id, user.Id, HomeCloudKinds.Assistant, cancellationToken);
        if (access is null)
        {
            return NotFound();
        }
        if (calendar is < 0 or > 2 || notes is < 0 or > 2)
        {
            return BadRequest("Unbekanntes Recht.");
        }
        access.Calendar = calendar;
        access.Notes = notes;
        await store.SaveAsync(access, user.Id, user.Name, HomeCloudKinds.Assistant, cancellationToken: cancellationToken);
        return RedirectToAction(nameof(Assistant));
    }

    [HttpDelete("/assistant/{id:long}")]
    public async Task<IActionResult> DeleteAssistant(long id, CancellationToken cancellationToken)
    {
        var user = HomeCloudUser.Current(User);
        var access = await GetEntityAsync<AssistantAccess>(id, user.Id, HomeCloudKinds.Assistant, cancellationToken);
        if (access is null)
        {
            return NotFound();
        }
        await store.DeleteAsync(id, user.Id, HomeCloudKinds.Assistant, cancellationToken);
        return RedirectToAction(nameof(Assistant));
    }

    private async Task<IActionResult> DashboardAsync(bool edit)
    {
        var user = HomeCloudUser.Current(User);
        await dashboard.EnsureDefaultsAsync(user, HttpContext.RequestAborted);
        var instances = await store.ListAsync<WidgetInstance>(user.Id, HomeCloudKinds.Widget, HttpContext.RequestAborted);
        var widgets = new List<WidgetViewModel>();
        foreach (var instance in instances.OrderBy(item => item.Y).ThenBy(item => item.X).ThenBy(item => item.Id))
        {
            widgets.Add(await BuildWidgetAsync(instance, user, edit, HttpContext.RequestAborted));
        }
        return View("Index", new DashboardViewModel
        {
            UserName = user.Name,
            Edit = edit,
            Widgets = widgets,
            AvailableWidgets = DashboardService.Definitions,
            AntiForgeryToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? "",
        });
    }

    private async Task<IActionResult> WidgetPartialAsync(long id, bool edit, CancellationToken cancellationToken,
        DateOnly? selectedDay = null, DateOnly? requestedMonth = null)
    {
        var user = HomeCloudUser.Current(User);
        var instance = await GetInstanceAsync(id, user.Id, cancellationToken);
        if (instance is null)
        {
            return NotFound();
        }
        return PartialView("Widgets/Widget", await BuildWidgetAsync(instance, user, edit, cancellationToken,
            selectedDay, requestedMonth));
    }

    private async Task<WidgetViewModel> BuildWidgetAsync(WidgetInstance instance, HomeCloudUserContext user, bool edit,
        CancellationToken cancellationToken, DateOnly? selectedDay = null, DateOnly? requestedMonth = null)
    {
        var model = new WidgetViewModel
        {
            Instance = instance,
            Title = DashboardService.Definition(instance.Type)?.Title ?? instance.Type,
            Edit = edit,
        };
        if (instance.Type is "notes" or "postit")
        {
            model.Notes = await store.ListAsync<Note>(user.Id, HomeCloudKinds.Note, cancellationToken);
            if (instance.Type == "postit")
            {
                model.Note = model.Notes.FirstOrDefault(note => note.Title == "Postit") ?? new Note { Title = "Postit" };
                model.NoteHtml = markdown.ToHtml(model.Note.Body);
            }
        }
        else if (instance.Type == "calendar")
        {
            model.Events = await store.ListAsync<CalendarEvent>(user.Id, HomeCloudKinds.Event, cancellationToken);
            model.UserName = user.Name;
            var now = DateTime.Now;
            var schoolHolidays = await LoadCalendarSchoolHolidaysAsync(instance, selectedDay, requestedMonth,
                now, cancellationToken);
            model.Calendar = CalendarWidgetService.Build(instance, model.Events, schoolHolidays, now,
                selectedDay, requestedMonth);
        }
        else if (instance.Type == "links")
        {
            model.Links = (await store.ListAsync<LinkItem>(user.Id, HomeCloudKinds.Link, cancellationToken))
                .Where(link => link.InstanceId == instance.Id).OrderBy(link => link.Sort).ToList();
        }
        else if (instance.Type == "wol")
        {
            model.Devices = (await store.ListAsync<WolDevice>(user.Id, HomeCloudKinds.WolDevice, cancellationToken))
                .Where(device => device.InstanceId == instance.Id).OrderBy(device => device.Sort).ToList();
        }
        else if (instance.Type == "weather")
        {
            model.Weather = await LoadWeatherAsync(instance, cancellationToken);
        }
        else if (instance.Type == "system")
        {
            model.SystemStatus = systemMetrics.GetView(instance.Id);
        }
        else if (instance.Type == "files")
        {
            var widget = new FilesWidgetViewModel
            {
                Writable = fileService is FileService service && service.Writable,
            };
            try
            {
                var entries = await fileService.ListAsync(cancellationToken: cancellationToken);
                widget.Entries = entries.Select(entry => new FilesWidgetEntry
                {
                    Name = entry.Name,
                    Path = entry.Path,
                    IsDirectory = entry.IsDirectory,
                    SizeText = entry.IsDirectory ? "" : FilesController.FormatSize(entry.Size),
                    Protected = fileService.IsProtected(entry.Path),
                }).ToArray();
                var space = await fileService.GetSpaceAsync(cancellationToken);
                if (space is not null)
                {
                    widget.SpaceText = $"{FilesController.FormatSize(space.Used)} von {FilesController.FormatSize(space.Total)} belegt · {FilesController.FormatSize(space.Free)} frei";
                    widget.SpacePercent = Math.Clamp((int)Math.Round(space.Percent, MidpointRounding.AwayFromZero), 0, 100);
                }
                else
                {
                    widget.Error = "Speicherplatz nicht verfügbar.";
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                widget.Error = exception.Message;
            }

            model.Files = widget;
        }
        return model;
    }

    private async Task<WidgetViewModel> NoteViewModelAsync(WidgetInstance instance, Note note, HomeCloudUserContext user,
        bool edit, CancellationToken cancellationToken)
    {
        var model = await BuildWidgetAsync(instance, user, edit, cancellationToken);
        model.Note = note;
        model.NoteOwnTitle = NoteText.OwnTitle(note);
        model.NoteHtml = markdown.ToHtml(note.Body);
        return model;
    }

    private async Task<IReadOnlyList<SchoolHoliday>> LoadCalendarSchoolHolidaysAsync(WidgetInstance instance,
        DateOnly? selectedDay, DateOnly? requestedMonth, DateTime now, CancellationToken cancellationToken)
    {
        var settings = CalendarWidgetService.ReadSettings(instance.Config);
        if (!settings.School || !GermanHolidayCalendar.TryParseState(settings.State, out var state)) return [];

        var today = DateOnly.FromDateTime(now);
        var month = requestedMonth ?? (selectedDay is { } selected
            ? new DateOnly(selected.Year, selected.Month, 1)
            : new DateOnly(today.Year, today.Month, 1));
        var first = new DateOnly(month.Year, month.Month, 1);
        var next = first.AddMonths(1);
        var from = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        var to = next.AddDays((8 - (int)next.DayOfWeek) % 7);
        var result = new List<SchoolHoliday>();
        await AddSchoolHolidaysAsync(from, to, state, result, cancellationToken);
        if (selectedDay is null)
        {
            await AddSchoolHolidaysAsync(today, today.AddYears(1), state, result, cancellationToken);
        }
        return result
            .GroupBy(item => item.Id)
            .Select(group => group.First())
            .OrderBy(item => item.StartDate)
            .ToList();
    }

    private async Task AddSchoolHolidaysAsync(DateOnly from, DateOnly toExclusive, GermanState state,
        List<SchoolHoliday> target, CancellationToken cancellationToken)
    {
        if (toExclusive <= from || toExclusive == DateOnly.MaxValue) return;
        try
        {
            var holidays = await schoolHolidayService.GetSchoolHolidaysAsync(state, from,
                toExclusive.AddDays(-1), cancellationToken);
            target.AddRange(holidays);
        }
        catch (SchoolHolidayException)
        {
            // Der Kalender bleibt auch ohne Netzverbindung mit Feiertagen nutzbar.
        }
        catch (ArgumentException)
        {
            // Ein sehr weit entfernter Monatswunsch hat keinen Schulferien-Cache.
        }
    }

    private async Task<WeatherResult?> LoadWeatherAsync(WidgetInstance instance, CancellationToken cancellationToken)
    {
        try
        {
            using var config = JsonDocument.Parse(instance.Config);
            if (!config.RootElement.TryGetProperty("latitude", out var latitude) ||
                !config.RootElement.TryGetProperty("longitude", out var longitude) ||
                !latitude.TryGetDouble(out var lat) || !longitude.TryGetDouble(out var lon))
            {
                return null;
            }
            return await weather.GetWeatherAsync(lat, lon, cancellationToken);
        }
        catch (JsonException)
        {
            return WeatherResult.Failure("Die Wetterkonfiguration ist ungültig.");
        }
    }

    private IActionResult NoteSavedResult(long widgetId, Note note, bool postit)
    {
        if (Request.Headers.ContainsKey("HX-Request") || Request.Headers.ContainsKey("X-Requested-With"))
        {
            return Json(new { id = note.Id, @base = note.BaseVersion });
        }
        var kind = postit ? "postit" : "notes";
        return Redirect($"/w/{widgetId}/{kind}/{note.Id}");
    }

    private static CalendarSettingsViewModel CalendarSettingsModel(WidgetInstance instance, string? notice = null)
    {
        var settings = CalendarWidgetService.ReadSettings(instance.Config);
        return new CalendarSettingsViewModel
        {
            Path = $"/w/{instance.Id}/calendar",
            State = settings.State,
            Special = settings.Special,
            School = settings.School,
            Notice = notice,
            States = CalendarWidgetService.States(),
        };
    }

    private static bool ReadCheckbox(string? value) =>
        string.Equals(value, "1", StringComparison.Ordinal) ||
        bool.TryParse(value, out var parsed) && parsed;

    private static DateOnly? ParseDay(string? value)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) || day.Year is < 1900 or > 2200)
        {
            return null;
        }
        return day;
    }

    private static string FormatDay(DateOnly day) =>
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<WidgetInstance?> GetInstanceAsync(long id, string userId, CancellationToken cancellationToken)
    {
        var instance = await GetEntityAsync<WidgetInstance>(id, userId, HomeCloudKinds.Widget, cancellationToken);
        if (instance is null)
        {
            return null;
        }

        // Die Route bestimmt den Widget-Typ. So kann ein Notiz-, Link- oder
        // Kalender-Endpunkt nicht versehentlich ein anderes Widget desselben
        // Benutzers verändern. Dashboard- und generische Widget-Routen bleiben
        // ohne einen solchen Pfadbestandteil und brauchen keine Typangabe.
        var expectedType = CurrentRouteWidgetType();
        return expectedType is null || instance.Type == expectedType ? instance : null;
    }

    private string? CurrentRouteWidgetType()
    {
        var segments = Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (segments.Contains("postit", StringComparer.Ordinal)) return "postit";
        if (segments.Contains("notes", StringComparer.Ordinal)) return "notes";
        if (segments.Contains("links", StringComparer.Ordinal)) return "links";
        if (segments.Contains("calendar", StringComparer.Ordinal)) return "calendar";
        return null;
    }

    private async Task<Note?> GetNoteAsync(long id, string userId, CancellationToken cancellationToken) =>
        await GetEntityAsync<Note>(id, userId, HomeCloudKinds.Note, cancellationToken);

    private async Task<T?> GetEntityAsync<T>(long id, string userId, string kind, CancellationToken cancellationToken)
        where T : HomeCloudEntity => await store.GetAsync<T>(id, userId, kind, cancellationToken);

    private static string NoteTitle(NoteInput input)
    {
        return !string.IsNullOrWhiteSpace(input.Title)
            ? input.Title.Trim()
            : NoteText.TitleFromBody(input.Body);
    }

    private static async Task<byte[]?> ReadLimitedBodyAsync(
        Stream body,
        int maximum,
        CancellationToken cancellationToken)
    {
        if (body.CanSeek && body.Length > maximum)
        {
            return null;
        }

        using var buffered = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var remaining = maximum + 1 - (int)buffered.Length;
            if (remaining <= 0)
            {
                return null;
            }

            var read = await body.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0)
            {
                break;
            }

            buffered.Write(buffer, 0, read);
        }

        return buffered.Length > maximum ? null : buffered.ToArray();
    }

    private static string NoteBase(Note note) => NoteText.Base(note);

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool ValidHttpUrl(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

/// <summary>Erzeugt und exportiert die iCalendar-Darstellung der Termine.</summary>
public static class CalendarService
{
    public static string CreateEvent(string? uid, EventInput input, DateTime start, DateTime end)
    {
        var id = string.IsNullOrWhiteSpace(uid) ? Guid.NewGuid().ToString() : uid;
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Orboard//HomeCloud//DE", "BEGIN:VEVENT",
            $"UID:{id}", $"DTSTAMP:{stamp}", $"SUMMARY:{Escape(input.Title)}",
        };
        if (!string.IsNullOrWhiteSpace(input.Location)) lines.Add($"LOCATION:{Escape(input.Location)}");
        if (!string.IsNullOrWhiteSpace(input.Description)) lines.Add($"DESCRIPTION:{Escape(input.Description)}");
        if (input.AllDay)
        {
            lines.Add($"DTSTART;VALUE=DATE:{start:yyyyMMdd}");
            lines.Add($"DTEND;VALUE=DATE:{end:yyyyMMdd}");
        }
        else
        {
            lines.Add($"DTSTART:{start:yyyyMMdd'T'HHmmss}");
            lines.Add($"DTEND:{end:yyyyMMdd'T'HHmmss}");
        }
        if (!string.Equals(input.Repeat, "never", StringComparison.OrdinalIgnoreCase))
        {
            var rule = string.Equals(input.Repeat, "custom", StringComparison.OrdinalIgnoreCase)
                ? input.RecurrenceRule
                : input.Repeat switch
                {
                    "daily" => "FREQ=DAILY",
                    "weekly" => "FREQ=WEEKLY",
                    "biweekly" => "FREQ=WEEKLY;INTERVAL=2",
                    "monthly" => "FREQ=MONTHLY",
                    "yearly" => "FREQ=YEARLY",
                    _ => "",
                };
            if (!string.IsNullOrWhiteSpace(rule))
            {
                if (input.Until is DateTime until)
                {
                    rule += $";UNTIL={until:yyyyMMdd'T'HHmmss'Z'}";
                }
                lines.Add($"RRULE:{rule}");
            }
        }
        lines.AddRange(["END:VEVENT", "END:VCALENDAR"]);
        return string.Join("\r\n", lines) + "\r\n";
    }

    public static string Export(IEnumerable<CalendarEvent> events)
    {
        var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Orboard//HomeCloud//DE" };
        foreach (var calendarEvent in events)
        {
            var ical = calendarEvent.ICal ?? string.Empty;
            var start = ical.IndexOf("BEGIN:VEVENT", StringComparison.Ordinal);
            var endMarker = "END:VEVENT";
            var end = ical.IndexOf(endMarker, StringComparison.Ordinal);
            if (start >= 0 && end >= start)
            {
                lines.Add(ical.Substring(start, end - start + endMarker.Length));
            }
            else
            {
                lines.AddRange([
                    "BEGIN:VEVENT",
                    $"UID:{Escape(calendarEvent.Uid)}",
                    $"DTSTAMP:{calendarEvent.UpdatedAt.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}",
                    $"SUMMARY:{Escape(calendarEvent.Title)}",
                    calendarEvent.AllDay
                        ? $"DTSTART;VALUE=DATE:{calendarEvent.StartsAt:yyyyMMdd}"
                        : $"DTSTART:{calendarEvent.StartsAt:yyyyMMdd'T'HHmmss}",
                    "END:VEVENT",
                ]);
            }
        }
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n");
}
