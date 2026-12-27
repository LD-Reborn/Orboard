using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Sicherer, paketfreier iCalendar-/ICS-Import.</summary>
public static class ICalendarImporter
{
    public const int MaxBytes = CalendarLimits.MaxICalendarBytes;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex DurationRegex = new(
        @"^P(?:(?<weeks>[0-9]+)W|(?:(?<days>[0-9]+)D)?(?:T(?:(?<hours>[0-9]+)H)?(?:(?<minutes>[0-9]+)M)?(?:(?<seconds>[0-9]+)S)?)?)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Importiert einen bereits dekodierten ICS-Text.</summary>
    public static IReadOnlyList<CalendarEventDefinition> Import(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(source);
        }
        catch (EncoderFallbackException exception)
        {
            throw new CalendarImportException("Der ICS-Text enthält ungültige Unicode-Surrogate.", exception);
        }

        if (byteCount > MaxBytes) throw TooLarge();
        return ImportDecoded(source);
    }

    /// <summary>Importiert striktes UTF-8; das Limit wird vor der Dekodierung geprüft.</summary>
    public static IReadOnlyList<CalendarEventDefinition> Import(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxBytes) throw TooLarge();
        string source;
        try
        {
            source = StrictUtf8.GetString(utf8.Span);
        }
        catch (DecoderFallbackException exception)
        {
            throw new CalendarImportException("Der ICS-Inhalt ist kein gültiges UTF-8.", exception);
        }

        return ImportDecoded(source);
    }

    /// <summary>
    /// Liest höchstens 20 MiB plus ein Byte aus einem Stream. Ein Seek-Stream mit
    /// größerer Länge wird ohne Lesen abgelehnt.
    /// </summary>
    public static async Task<IReadOnlyList<CalendarEventDefinition>> ImportAsync(
        Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Der Stream ist nicht lesbar.", nameof(stream));
        if (stream.CanSeek && stream.Length > MaxBytes) throw TooLarge();

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaxBytes) throw TooLarge();
            buffer.Write(chunk, 0, read);
        }

        return Import(buffer.ToArray());
    }

    /// <summary>
    /// Importiert vollständige Kalenderressourcen. Alle VEVENT mit derselben UID,
    /// einschließlich Overrides und benötigter VTIMEZONE, bleiben erhalten.
    /// </summary>
    public static CalendarImportResult ImportResources(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            if (StrictUtf8.GetByteCount(source) > MaxBytes) throw TooLarge();
        }
        catch (EncoderFallbackException exception)
        {
            throw new CalendarImportException("Der ICS-Text enthält ungültige Unicode-Surrogate.", exception);
        }
        return ImportResourcesDecoded(source);
    }

    /// <summary>Importiert vollständige Ressourcen aus striktem UTF-8.</summary>
    public static CalendarImportResult ImportResources(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxBytes) throw TooLarge();
        string source;
        try
        {
            source = StrictUtf8.GetString(utf8.Span);
        }
        catch (DecoderFallbackException exception)
        {
            throw new CalendarImportException("Der ICS-Inhalt ist kein gültiges UTF-8.", exception);
        }
        return ImportResourcesDecoded(source);
    }

    /// <summary>Liest und importiert vollständige Kalenderressourcen aus einem Stream.</summary>
    public static async Task<CalendarImportResult> ImportResourcesAsync(
        Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Der Stream ist nicht lesbar.", nameof(stream));
        if (stream.CanSeek && stream.Length > MaxBytes) throw TooLarge();

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaxBytes) throw TooLarge();
            buffer.Write(chunk, 0, read);
        }
        return ImportResources(buffer.ToArray());
    }

    private static CalendarImportException TooLarge() =>
        new($"Der iCalendar-Inhalt überschreitet das Limit von {MaxBytes} Bytes (20 MiB).");

    private static IReadOnlyList<CalendarEventDefinition> ImportDecoded(string source)
    {
        var root = ParseImportDocument(source);
        var eventComponents = root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
        if (eventComponents.Count > CalendarLimits.MaxImportedEvents)
        {
            throw new CalendarImportException($"Es dürfen höchstens {CalendarLimits.MaxImportedEvents} VEVENT importiert werden.");
        }

        var events = new List<CalendarEventDefinition>(eventComponents.Count);
        foreach (var component in eventComponents) events.Add(ParseEvent(component));
        return new ReadOnlyCollection<CalendarEventDefinition>(events);
    }

    private static Component ParseImportDocument(string source)
    {
        if (source.Length > 0 && source[0] == '\uFEFF') source = source[1..];
        var normalized = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        normalized = normalized.TrimEnd('\n');
        if (normalized.Length == 0) throw new CalendarImportException("Der iCalendar-Inhalt ist leer.");

        var logicalLines = new List<string>();
        foreach (var line in normalized.Split('\n'))
        {
            if (line.Length == 0) throw new CalendarImportException("Leere iCalendar-Zeilen sind nicht zulässig.");
            if (line[0] is ' ' or '\t')
            {
                if (logicalLines.Count == 0)
                {
                    throw new CalendarImportException("Die erste iCalendar-Zeile ist eine Fortsetzung.");
                }

                logicalLines[^1] += line[1..];
            }
            else
            {
                logicalLines.Add(line);
            }
        }

        var root = ParseDocument(logicalLines);
        if (!root.Name.Equals("VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            throw new CalendarImportException("Die Wurzelkomponente muss VCALENDAR sein.");
        }

        var version = RequiredSingle(root, "VERSION");
        if (!string.Equals(version.Value.Trim(), "2.0", StringComparison.Ordinal))
        {
            throw new CalendarImportException("Nur iCalendar VERSION 2.0 wird unterstützt.");
        }

        var productId = OptionalSingle(root, "PRODID");
        if (productId is not null && productId.Value.Length == 0)
        {
            throw new CalendarImportException("PRODID darf nicht leer sein.");
        }
        return root;
    }

    private static CalendarImportResult ImportResourcesDecoded(string source)
    {
        var root = ParseImportDocument(source);
        var eventComponents = root.Children.Where(component =>
            component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)).ToList();
        if (eventComponents.Count > CalendarLimits.MaxImportedEvents)
        {
            throw new CalendarImportException($"Es dürfen höchstens {CalendarLimits.MaxImportedEvents} VEVENT importiert werden.");
        }

        var zones = new Dictionary<string, Component>(StringComparer.Ordinal);
        var skipped = 0;
        foreach (var component in root.Children)
        {
            if (component.Name.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var id = OptionalSingle(component, "TZID")?.TextValue();
                    if (!string.IsNullOrEmpty(id)) zones[id] = component;
                }
                catch (CalendarImportException)
                {
                    // Eine defekte Zeitzone wird nicht mit importiert.
                }
            }
            else if (!component.Name.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
            }
        }

        var groups = new Dictionary<string, List<Component>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var component in eventComponents)
        {
            // Fehlende Kennungen und Zeitstempel ergänzt Go ebenfalls beim Import.
            // Vorhandene, auch ungültige Werte bleiben für die Gruppenprüfung erhalten.
            var uidProperty = component.Properties.FirstOrDefault(property =>
                property.Name.Equals("UID", StringComparison.OrdinalIgnoreCase));
            if (uidProperty is null)
            {
                var generatedUid = $"{Guid.NewGuid():N}@homecloud";
                component.Properties.Add(ParseContentLine($"UID:{generatedUid}"));
                uidProperty = component.Properties[^1];
            }
            if (!component.Properties.Any(property =>
                    property.Name.Equals("DTSTAMP", StringComparison.OrdinalIgnoreCase)))
            {
                var stamp = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                component.Properties.Add(ParseContentLine($"DTSTAMP:{stamp}"));
            }

            var uid = uidProperty.Value;
            if (!groups.TryGetValue(uid, out var group))
            {
                group = new List<Component>();
                groups.Add(uid, group);
                order.Add(uid);
            }
            group.Add(component);
        }

        var resources = new List<CalendarImportResource>();
        foreach (var uid in order)
        {
            try
            {
                resources.Add(CreateImportResource(root, zones, groups[uid]));
            }
            catch (Exception exception) when (exception is CalendarImportException or CalDavValidationException
                                               or ArgumentException or InvalidOperationException
                                               or FormatException or OverflowException)
            {
                // Eine ungültige UID-Gruppe wird übersprungen; andere Termine
                // der Datei bleiben importierbar.
                skipped++;
            }
        }
        return new CalendarImportResult(new ReadOnlyCollection<CalendarImportResource>(resources), skipped);
    }

    private static CalendarImportResource CreateImportResource(Component sourceRoot,
        IReadOnlyDictionary<string, Component> zones, IReadOnlyList<Component> events)
    {
        if (events.Count == 0) throw new CalendarImportException("Die UID-Gruppe enthält keinen VEVENT.");
        var uid = RequiredSingle(events[0], "UID").TextValue();
        if (uid.Length == 0 || uid.Length > 1024 || uid.Any(char.IsControl))
        {
            throw new CalendarImportException("UID ist leer, zu lang oder enthält Steuerzeichen.");
        }

        var masters = 0;
        foreach (var component in events)
        {
            if (!string.Equals(RequiredSingle(component, "UID").TextValue(), uid, StringComparison.Ordinal))
            {
                throw new CalendarImportException("Eine UID-Gruppe enthält unterschiedliche UIDs.");
            }
            if (OptionalSingle(component, "RECURRENCE-ID") is null) masters++;
            ParseDateValue(RequiredSingle(component, "DTSTART"));
        }
        if (masters > 1) throw new CalendarImportException("Eine UID-Gruppe darf nur einen Master-VEVENT enthalten.");

        var root = new CalDavService.Component("VCALENDAR");
        root.Properties.Add(ToCalDavContentLine(RequiredSingle(sourceRoot, "VERSION")));
        var productId = OptionalSingle(sourceRoot, "PRODID");
        root.Properties.Add(ToCalDavContentLine(productId ?? ParseContentLine("PRODID:-//Orboard//HomeCloud//DE")));

        var usedZones = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var component in events)
        {
            foreach (var property in component.Properties)
            {
                var id = property.Parameter("TZID");
                if (!string.IsNullOrEmpty(id)) usedZones.Add(id);
            }
        }
        foreach (var id in usedZones)
        {
            if (zones.TryGetValue(id, out var zone)) root.Children.Add(ToCalDavComponent(zone));
        }
        foreach (var component in events) root.Children.Add(ToCalDavComponent(component));

        var ical = CalDavService.WriteDocument(new CalDavService.Document(root));
        if (Encoding.UTF8.GetByteCount(ical) > CalDavService.MaxICalendarBytes)
        {
            throw new CalendarImportException("Eine importierte Kalenderressource überschreitet das Limit von 1 MiB.");
        }
        // Prüft auch die für Dashboard-Metadaten benötigten Master-Angaben,
        // bevor die Ressource in den Store geschrieben wird.
        CalendarDocumentService.ReadDetails(ical);
        return new CalendarImportResource(uid, ical);
    }

    private static CalDavService.Component ToCalDavComponent(Component source)
    {
        var target = new CalDavService.Component(source.Name);
        foreach (var property in source.Properties) target.Properties.Add(ToCalDavContentLine(property));
        foreach (var child in source.Children) target.Children.Add(ToCalDavComponent(child));
        return target;
    }

    private static CalDavService.ContentLine ToCalDavContentLine(ContentLine property) =>
        new(property.Raw, property.Name, property.Value,
            property.Parameters.Select(parameter => new CalDavService.Parameter(parameter.Name, parameter.Value)).ToArray(),
            property.Prefix);

    private static Component ParseDocument(IEnumerable<string> logicalLines)
    {
        Component? root = null;
        var stack = new Stack<Component>();
        var componentCount = 0;
        foreach (var logicalLine in logicalLines)
        {
            if (logicalLine.Any(character => char.IsControl(character) && character != '\t'))
            {
                throw new CalendarImportException("Steuerzeichen in iCalendar-Zeilen sind nicht zulässig.");
            }

            var line = ParseContentLine(logicalLine);
            if (line.Name.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count >= CalendarLimits.MaxComponentDepth)
                {
                    throw new CalendarImportException("Die iCalendar-Komponentenverschachtelung ist zu tief.");
                }

                var componentName = line.Value.Trim();
                if (!IsToken(componentName)) throw new CalendarImportException("Ungültiger Komponentenname.");
                componentCount++;
                if (componentCount > 50_000) throw new CalendarImportException("Zu viele iCalendar-Komponenten.");
                var component = new Component(componentName);
                if (stack.Count == 0)
                {
                    if (root is not null) throw new CalendarImportException("Mehrere Wurzelkomponenten gefunden.");
                    root = component;
                }
                else
                {
                    stack.Peek().Children.Add(component);
                }

                stack.Push(component);
            }
            else if (line.Name.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0 || !stack.Peek().Name.Equals(line.Value.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new CalendarImportException("END passt nicht zu BEGIN.");
                }

                stack.Pop();
            }
            else
            {
                if (stack.Count == 0) throw new CalendarImportException("Eigenschaft außerhalb einer Komponente.");
                if (stack.Peek().Properties.Count >= CalendarLimits.MaxPropertiesPerComponent)
                {
                    throw new CalendarImportException("Zu viele Eigenschaften in einer Komponente.");
                }

                stack.Peek().Properties.Add(line);
            }
        }

        if (root is null || stack.Count != 0)
        {
            throw new CalendarImportException("VCALENDAR ist nicht vollständig geschlossen.");
        }

        return root;
    }

    private static CalendarEventDefinition ParseEvent(Component component)
    {
        try
        {
            var uid = RequiredSingle(component, "UID").TextValue();
            if (uid.Length == 0 || uid.Length > 1024 || uid.Any(char.IsControl))
            {
                throw new CalendarImportException("UID ist leer, zu lang oder enthält Steuerzeichen.");
            }

            var startProperty = RequiredSingle(component, "DTSTART");
            var start = ParseDateValue(startProperty);
            var endProperty = OptionalSingle(component, "DTEND");
            var durationProperty = OptionalSingle(component, "DURATION");
            if (endProperty is not null && durationProperty is not null)
            {
                throw new CalendarImportException("DTEND und DURATION dürfen nicht gemeinsam auftreten.");
            }

            if (OptionalSingle(component, "RECURRENCE-ID") is not null ||
                OptionalSingle(component, "RDATE") is not null ||
                OptionalSingle(component, "EXRULE") is not null)
            {
                throw new CalendarImportException(
                    "RECURRENCE-ID, RDATE und EXRULE werden vom Import nicht unterstützt.");
            }

            var stampProperty = OptionalSingle(component, "DTSTAMP");
            if (stampProperty is not null) ParseDateValue(stampProperty);

            CalendarDateValue? end = endProperty is null ? null : ParseDateValue(endProperty);
            if (end is not null && end.Value.IsAllDay != start.IsAllDay)
            {
                throw new CalendarImportException("DTSTART und DTEND müssen denselben Werttyp haben.");
            }

            if (durationProperty is not null)
            {
                var duration = ParseDuration(durationProperty.Value, start.IsAllDay);
                end = AddDuration(start, duration);
            }
            var recurrenceRule = OptionalSingle(component, "RRULE")?.Value.Trim();
            if (recurrenceRule is not null) CalendarRecurrenceRule.Parse(recurrenceRule);

            var excludedDates = new List<CalendarDateValue>();
            foreach (var property in component.Properties.Where(property =>
                         property.Name.Equals("EXDATE", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var rawValue in property.Value.Split(',', StringSplitOptions.None))
                {
                    if (string.IsNullOrWhiteSpace(rawValue))
                    {
                        throw new CalendarImportException("EXDATE enthält einen leeren Wert.");
                    }

                    var excluded = ParseDateValue(property.WithValue(rawValue.Trim()));
                    if (excluded.IsAllDay != start.IsAllDay)
                    {
                        throw new CalendarImportException("EXDATE muss denselben Werttyp wie DTSTART haben.");
                    }

                    excludedDates.Add(excluded);
                    if (excludedDates.Count > CalendarLimits.MaxImportedExcludedDates)
                    {
                        throw new CalendarImportException("Zu viele EXDATE-Werte in einem VEVENT.");
                    }
                }
            }

            var summary = OptionalSingle(component, "SUMMARY")?.TextValue() ?? string.Empty;
            var location = OptionalSingle(component, "LOCATION")?.TextValue();
            var description = OptionalSingle(component, "DESCRIPTION")?.TextValue();
            return new CalendarEventDefinition(
                uid, start, end, summary, location, description, recurrenceRule, excludedDates);
        }
        catch (CalendarImportException)
        {
            throw;
        }
        catch (CalendarRecurrenceException exception)
        {
            throw new CalendarImportException("Der VEVENT enthält eine ungültige RRULE.", exception);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new CalendarImportException("Der VEVENT enthält ungültige Datum-, Zeit- oder Dauerwerte.", exception);
        }
    }

    private static CalendarDateValue ParseDateValue(ContentLine property)
    {
        var raw = property.Value.Trim();
        var valueType = property.Parameter("VALUE");
        if (valueType is not null &&
            !valueType.Equals("DATE", StringComparison.OrdinalIgnoreCase) &&
            !valueType.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase))
        {
            throw new CalendarImportException($"VALUE={valueType} wird bei {property.Name} nicht unterstützt.");
        }

        var isDate = valueType?.Equals("DATE", StringComparison.OrdinalIgnoreCase) == true ||
                     valueType is null && raw.Length == 8;
        if (isDate)
        {
            if (valueType?.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase) == true || raw.Length != 8 ||
                !DateOnly.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                throw new CalendarImportException($"Ungültiges Datum in {property.Name}.");
            }

            return CalendarDateValue.FromDate(date);
        }

        if (raw.Length == 8) throw new CalendarImportException($"Ungültige Datum-Uhrzeit in {property.Name}.");
        var isUtc = raw.EndsWith("Z", StringComparison.Ordinal);
        var dateTimeValue = isUtc ? raw[..^1] : raw;
        if (!DateTime.TryParseExact(dateTimeValue, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local))
        {
            throw new CalendarImportException($"Ungültiger Zeitpunkt in {property.Name}.");
        }

        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var timeZoneId = property.Parameter("TZID");
        if (isUtc)
        {
            if (!string.IsNullOrEmpty(timeZoneId))
            {
                throw new CalendarImportException("UTC-Zeitpunkte dürfen kein TZID enthalten.");
            }

            return CalendarDateValue.FromUtc(new DateTimeOffset(local, TimeSpan.Zero));
        }

        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try
            {
                var timeZone = CalendarTimeZones.Resolve(timeZoneId);
                return CalendarDateValue.FromTimeZone(local, timeZoneId, timeZone);
            }
            catch (ArgumentException exception)
            {
                throw new CalendarImportException($"TZID '{timeZoneId}' ist ungültig oder nicht verfügbar.", exception);
            }
        }

        if (timeZoneId is not null) throw new CalendarImportException("TZID darf nicht leer sein.");
        return CalendarDateValue.FromFloating(local);
    }

    private static TimeSpan ParseDuration(string value, bool allDay)
    {
        var match = DurationRegex.Match(value.Trim());
        if (!match.Success || !match.Groups.Cast<Group>().Any(group => group.Success && group.Index > 0))
        {
            throw new CalendarImportException($"Ungültige DURATION '{value}'.");
        }

        try
        {
            var weeks = ParseGroup(match, "weeks");
            var days = ParseGroup(match, "days");
            var hours = ParseGroup(match, "hours");
            var minutes = ParseGroup(match, "minutes");
            var seconds = ParseGroup(match, "seconds");
            var hasTimeDesignator = value.Contains("T", StringComparison.Ordinal);
            var hasTimeComponent = match.Groups["hours"].Success || match.Groups["minutes"].Success ||
                                   match.Groups["seconds"].Success;
            if (hasTimeDesignator && !hasTimeComponent)
            {
                throw new CalendarImportException("DURATION enthält einen T-Designer ohne Zeitkomponente.");
            }

            if (allDay && (hours != 0 || minutes != 0 || seconds != 0))
            {
                throw new CalendarImportException("Ganztägige DURATION darf keine Uhrzeitanteile enthalten.");
            }

            var totalDays = checked(weeks * 7 + days);
            var duration = TimeSpan.FromTicks(checked(totalDays * TimeSpan.TicksPerDay)) +
                           TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes) +
                           TimeSpan.FromSeconds(seconds);
            if (duration <= TimeSpan.Zero) throw new CalendarImportException("DURATION muss positiv sein.");
            return duration;
        }
        catch (CalendarImportException)
        {
            throw;
        }
        catch (Exception exception) when (exception is OverflowException or FormatException or ArgumentOutOfRangeException)
        {
            throw new CalendarImportException("DURATION überschreitet den unterstützten Datumsbereich.", exception);
        }
    }

    private static long ParseGroup(Match match, string name) =>
        match.Groups[name].Success
            ? long.Parse(match.Groups[name].Value, NumberStyles.None, CultureInfo.InvariantCulture)
            : 0;

    private static CalendarDateValue AddDuration(CalendarDateValue start, TimeSpan duration)
    {
        try
        {
            if (start.IsAllDay)
            {
                if (duration.Ticks % TimeSpan.TicksPerDay != 0)
                {
                    throw new CalendarImportException("Ganztägige DURATION muss ganze Tage enthalten.");
                }

                return CalendarDateValue.FromDate(start.Date.AddDays(duration.Days));
            }

            if (start.Kind == CalendarDateValueKind.Zoned)
            {
                var instant = start.Value + duration;
                var timeZone = CalendarTimeZones.Resolve(start.TimeZoneId);
                return CalendarDateValue.FromZonedInstant(instant, start.TimeZoneId!, timeZone);
            }

            if (start.Kind == CalendarDateValueKind.Utc)
            {
                return CalendarDateValue.FromUtc(start.Value + duration);
            }

            return start.WithLocalDateTime(start.LocalDateTime + duration);
        }
        catch (CalendarImportException)
        {
            throw;
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException or ArgumentException)
        {
            throw new CalendarImportException("DURATION überschreitet den unterstützten Datumsbereich.", exception);
        }
    }

    private static ContentLine ParseContentLine(string logicalLine)
    {
        var colon = FindOutsideQuotes(logicalLine, ':');
        if (colon <= 0) throw new CalendarImportException("iCalendar-Zeile ohne Doppelpunkt.");
        var left = logicalLine[..colon];
        var parts = SplitOutsideQuotes(left, ';');
        var name = parts[0];
        if (!IsToken(name)) throw new CalendarImportException("Ungültiger Eigenschaftsname.");
        var parameters = new List<Parameter>();
        for (var index = 1; index < parts.Count; index++)
        {
            var part = parts[index];
            var equals = FindOutsideQuotes(part, '=');
            if (equals <= 0) throw new CalendarImportException("Ungültiger iCalendar-Parameter.");
            var parameterName = part[..equals];
            if (!IsToken(parameterName)) throw new CalendarImportException("Ungültiger Parametername.");
            var parameterValue = Unquote(part[(equals + 1)..].Trim());
            parameters.Add(new Parameter(parameterName, parameterValue));
        }

        return new ContentLine(name, logicalLine[(colon + 1)..], parameters, logicalLine, logicalLine[..(colon + 1)]);
    }

    private static string Unquote(string value)
    {
        if (value.Length == 0) return value;
        if (value[0] == '"' || value[^1] == '"')
        {
            if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
            {
                throw new CalendarImportException("Nicht geschlossener Parameterwert.");
            }

            return value[1..^1];
        }

        return value;
    }

    private static int FindOutsideQuotes(string value, char sought)
    {
        var quoted = false;
        var escaped = false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (quoted && character == '\\')
            {
                escaped = true;
                continue;
            }

            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (character == sought && !quoted) return index;
        }

        if (quoted) throw new CalendarImportException("Nicht geschlossener Anführungsstrich.");
        return -1;
    }

    private static List<string> SplitOutsideQuotes(string value, char separator)
    {
        var parts = new List<string>();
        var quoted = false;
        var escaped = false;
        var start = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (quoted && character == '\\')
            {
                escaped = true;
                continue;
            }

            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (character == separator && !quoted)
            {
                parts.Add(value[start..index]);
                start = index + 1;
            }
        }

        if (quoted) throw new CalendarImportException("Nicht geschlossener Anführungsstrich.");
        parts.Add(value[start..]);
        return parts;
    }

    private static bool IsToken(string value) =>
        value.Length > 0 && value.All(character => char.IsLetterOrDigit(character) || character == '-');

    private static ContentLine RequiredSingle(Component component, string name) =>
        OptionalSingle(component, name) ?? throw new CalendarImportException($"{name} fehlt in {component.Name}.");

    private static ContentLine? OptionalSingle(Component component, string name)
    {
        var properties = component.Properties.Where(property =>
            property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (properties.Count > 1) throw new CalendarImportException($"{name} darf nur einmal vorkommen.");
        return properties.FirstOrDefault();
    }

    private sealed class Component
    {
        public Component(string name) => Name = name;
        public string Name { get; }
        public List<ContentLine> Properties { get; } = [];
        public List<Component> Children { get; } = [];
    }

    private sealed class ContentLine
    {
        public ContentLine(string name, string value, IReadOnlyList<Parameter> parameters, string raw, string prefix)
        {
            Name = name;
            Value = value;
            Parameters = parameters;
            Raw = raw;
            Prefix = prefix;
        }

        public string Name { get; }
        public string Value { get; }
        public IReadOnlyList<Parameter> Parameters { get; }
        public string Raw { get; }
        public string Prefix { get; }

        public ContentLine WithValue(string value) => new(Name, value, Parameters, Prefix + value, Prefix);

        public string? Parameter(string name) => Parameters.LastOrDefault(parameter =>
            parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

        public string TextValue()
        {
            var result = new StringBuilder();
            for (var index = 0; index < Value.Length; index++)
            {
                if (Value[index] == '\\')
                {
                    if (index + 1 >= Value.Length) throw new CalendarImportException("Ungültiger Text-Escape in iCalendar.");
                    var escaped = Value[++index];
                    result.Append(escaped switch
                    {
                        'n' or 'N' => '\n',
                        '\\' or ';' or ',' or ':' => escaped,
                        _ => throw new CalendarImportException($"Unbekannter Text-Escape '\\{escaped}'."),
                    });
                }
                else
                {
                    result.Append(Value[index]);
                }
            }

            return result.ToString();
        }
    }

    private sealed record Parameter(string Name, string Value);
}
