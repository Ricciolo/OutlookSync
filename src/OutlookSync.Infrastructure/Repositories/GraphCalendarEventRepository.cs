using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Identity.Client;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Repositories;
using OutlookSync.Domain.ValueObjects;
using OutlookSync.Infrastructure.Authentication;

namespace OutlookSync.Infrastructure.Repositories;

/// <summary>Microsoft Graph implementation of the calendar repository.</summary>
public sealed class GraphCalendarEventRepository(Credential credential, HttpClient httpClient) : ICalendarEventRepository
{
    private const string GraphRoot = "https://graph.microsoft.com/v1.0/";
    private const string OriginalProperty = "String {C11FF724-AA03-4555-9952-8FA248A11C3E} Name OriginalEventId";
    private const string BindingProperty = "String {C11FF724-AA03-4555-9952-8FA248A11C3E} Name SourceCalendarBindingId";
    private const string GraphIdPrefix = "GraphImmutableId:";
    private readonly Dictionary<string, string> _calendarIds = new(StringComparer.Ordinal);
    private IPublicClientApplication? _app;
    private IAccount? _account;
    private readonly Func<CancellationToken, Task<string>>? _tokenProvider;

    internal GraphCalendarEventRepository(Credential credential, HttpClient httpClient, Func<CancellationToken, Task<string>> tokenProvider)
        : this(credential, httpClient)
    {
        _tokenProvider = tokenProvider;
    }

    /// <inheritdoc/>
    public async Task InitAsync(CancellationToken cancellationToken = default)
    {
        if (_app != null || _tokenProvider != null)
        {
            return;
        }

        IPublicClientApplication app = MsalHelper.CreatePublicClientApplication();
        MsalHelper.ConfigureTokenCache(app, () => credential.StatusData, credential.UpdateStatusData);
        IAccount? account = (await app.GetAccountsAsync().ConfigureAwait(false)).SingleOrDefault();
        if (account == null)
        {
            credential.MarkTokenAsInvalid();
            throw new InvalidOperationException("No cached authentication found. Please authenticate again.");
        }

        try
        {
            await app.AcquireTokenSilent(MsalHelper.GraphScopes, account).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MsalUiRequiredException ex)
        {
            credential.MarkTokenAsInvalid();
            throw new InvalidOperationException("Graph authentication requires user interaction.", ex);
        }

        _account = account;
        _app = app;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<AvailableCalendar>> GetAvailableCalendarsAsync(CancellationToken cancellationToken = default)
    {
        List<JsonObject> values = await ReadPagesAsync("me/calendars?$select=id,name&$top=100", cancellationToken).ConfigureAwait(false);
        return values.Select(c => new AvailableCalendar { ExternalId = RequiredString(c, "id"), Name = RequiredString(c, "name") }).ToList();
    }

    /// <inheritdoc/>
    public async Task<AvailableCalendar?> GetAvailableCalendarByIdAsync(string calendarExternalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(calendarExternalId);
        var id = await ResolveCalendarIdAsync(calendarExternalId, cancellationToken).ConfigureAwait(false);
        JsonObject? calendar = await SendAsync(HttpMethod.Get, $"me/calendars/{Escape(id)}?$select=id,name", null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        return calendar == null ? null : new AvailableCalendar { ExternalId = RequiredString(calendar, "id"), Name = RequiredString(calendar, "name") };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CalendarEvent>> GetAllAsync(string calendarExternalId, CancellationToken cancellationToken = default)
    {
        var id = await ResolveCalendarIdAsync(calendarExternalId, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.Now;
        var start = Escape(now.AddDays(-7).ToString("O", CultureInfo.InvariantCulture));
        var end = Escape(now.AddDays(30).ToString("O", CultureInfo.InvariantCulture));
        var path = $"me/calendars/{Escape(id)}/calendarView?startDateTime={start}&endDateTime={end}&$top=100&{ExpandMetadata()}";
        return (await ReadPagesAsync(path, cancellationToken).ConfigureAwait(false)).Select(MapEvent).ToList();
    }

    /// <inheritdoc/>
    public async Task<CalendarEvent?> FindCopiedEventAsync(string originalEventExternalId, Guid sourceCalendarBindingId, string targetCalendarExternalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalEventExternalId);
        IReadOnlyList<CalendarEvent> copies = await GetCopiedEventsAsync(sourceCalendarBindingId, targetCalendarExternalId, cancellationToken).ConfigureAwait(false);
        if (copies.Any(e => e.OriginalEventIdIsLegacy))
        {
            throw new InvalidOperationException("Legacy copied-event identifiers must be reconciled using the source mailbox before finding copies.");
        }

        var matches = copies.Where(e => e.OriginalEventId == originalEventExternalId).ToList();
        if (matches.Count > 1)
        {
            throw new InvalidOperationException("Multiple copies exist for the same source event; reconciliation is required.");
        }

        return matches.SingleOrDefault();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CalendarEvent>> GetCopiedEventsAsync(Guid sourceCalendarBindingId, string targetCalendarExternalId, CancellationToken cancellationToken = default)
    {
        var id = await ResolveCalendarIdAsync(targetCalendarExternalId, cancellationToken).ConfigureAwait(false);
        var path = $"me/calendars/{Escape(id)}/events?$top=100&{ExpandMetadata()}";
        List<JsonObject> values = await ReadPagesAsync(path, cancellationToken).ConfigureAwait(false);
        List<CalendarEvent> events = [];
        HashSet<string> originalIds = new(StringComparer.Ordinal);
        foreach (JsonObject value in values)
        {
            var original = GetExtendedProperty(value, OriginalProperty);
            var binding = GetExtendedProperty(value, BindingProperty);
            if (original == null && binding == null)
            {
                continue;
            }

            if (!Guid.TryParse(binding, out Guid mappedBinding) || string.IsNullOrWhiteSpace(original))
            {
                throw new InvalidOperationException("Incomplete copied-event metadata requires reconciliation before synchronization.");
            }

            if (mappedBinding != sourceCalendarBindingId)
            {
                continue;
            }

            if (original == GraphIdPrefix)
            {
                throw new InvalidOperationException("Legacy or invalid copied-event identifiers require reconciliation before synchronization.");
            }

            CalendarEvent mapped = MapEvent(value);
            if (string.IsNullOrWhiteSpace(mapped.OriginalEventId))
            {
                throw new InvalidOperationException("Copied-event metadata contains an empty source identifier.");
            }

            if (mapped.SourceCalendarBindingId != sourceCalendarBindingId || !originalIds.Add(mapped.OriginalEventId!))
            {
                throw new InvalidOperationException("Ambiguous copied-event metadata requires reconciliation before synchronization.");
            }

            events.Add(mapped);
        }

        return events;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> TranslateLegacyEventIdsAsync(IReadOnlyCollection<string> legacyEventIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(legacyEventIds);
        HashSet<string> requested = new(StringComparer.Ordinal);
        foreach (var id in legacyEventIds)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (!requested.Add(id))
            {
                throw new InvalidOperationException("Duplicate legacy identifiers cannot be reconciled unambiguously.");
            }
        }

        Dictionary<string, string> mapping = new(StringComparer.Ordinal);
        HashSet<string> convertedIds = new(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var batch in requested.Chunk(1000))
        {
            JsonArray inputIds = [];
            foreach (var id in batch)
            {
                inputIds.Add(id);
            }

            JsonObject payload = new() { ["inputIds"] = inputIds, ["sourceIdType"] = "ewsId", ["targetIdType"] = "restImmutableEntryId" };
            JsonObject response = (await SendAsync(HttpMethod.Post, "me/translateExchangeIds", payload, cancellationToken).ConfigureAwait(false))!;
            JsonArray results = response["value"] as JsonArray ?? throw new InvalidOperationException("Event ID translation returned no results.");
            HashSet<string> batchIds = new(batch, StringComparer.Ordinal);
            if (results.Count != batch.Length)
            {
                throw new InvalidOperationException("Event ID translation did not reconcile every requested identifier.");
            }

            foreach (JsonNode? node in results)
            {
                if (node is not JsonObject result)
                {
                    throw new InvalidOperationException("An event identifier could not be reconciled in the source mailbox.");
                }

                var source = RequiredString(result, "sourceId");
                if (!batchIds.Contains(source) || !seen.Add(source))
                {
                    throw new InvalidOperationException("Event ID translation returned ambiguous or unexpected identifiers.");
                }

                JsonNode? error = result["errorDetails"] ?? result["error"];
                if (error is not null)
                {
                    if (error is JsonObject errorDetails && errorDetails["code"] is JsonValue codeValue &&
                        codeValue.TryGetValue<string>(out var code) && code == "NotFound" &&
                        result["targetId"] is null)
                    {
                        continue;
                    }

                    throw new InvalidOperationException("Microsoft Graph failed to translate a legacy event identifier.");
                }

                var target = RequiredString(result, "targetId");
                if (string.IsNullOrWhiteSpace(target) || !mapping.TryAdd(source, target) || !convertedIds.Add(target))
                {
                    throw new InvalidOperationException("Event ID translation returned ambiguous or unexpected identifiers.");
                }
            }
        }

        return mapping;
    }

    /// <inheritdoc/>
    public async Task<bool> EventExistsAsync(string eventExternalId, string calendarExternalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventExternalId);
        var calendarId = await ResolveCalendarIdAsync(calendarExternalId, cancellationToken).ConfigureAwait(false);
        JsonObject? result = await SendAsync(HttpMethod.Get, $"me/calendars/{Escape(calendarId)}/events/{Escape(eventExternalId)}?$select=id", null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        if (result == null)
        {
            return false;
        }

        if (!string.Equals(RequiredString(result, "id"), eventExternalId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Graph returned an unexpected source event identifier.");
        }

        return true;
    }

    /// <inheritdoc/>
    public async Task AddAsync(CalendarEvent calendarEvent, string calendarExternalId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        var id = await ResolveCalendarIdAsync(calendarExternalId, cancellationToken).ConfigureAwait(false);
        JsonObject result = (await SendAsync(HttpMethod.Post, $"me/calendars/{Escape(id)}/events", CreatePayload(calendarEvent), cancellationToken).ConfigureAwait(false))!;
        calendarEvent.ExternalId = RequiredString(result, "id");
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(CalendarEvent calendarEvent, string calendarExternalId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        ArgumentException.ThrowIfNullOrWhiteSpace(calendarEvent.ExternalId);
        var id = await ResolveCalendarIdAsync(calendarExternalId, cancellationToken).ConfigureAwait(false);
        await SendAsync(HttpMethod.Patch, $"me/calendars/{Escape(id)}/events/{Escape(calendarEvent.ExternalId)}", CreatePayload(calendarEvent), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string eventExternalId, string calendarExternalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventExternalId);
        var id = await ResolveCalendarIdAsync(calendarExternalId, cancellationToken).ConfigureAwait(false);
        JsonObject? result = await SendAsync(HttpMethod.Delete, $"me/calendars/{Escape(id)}/events/{Escape(eventExternalId)}", null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        return result != null;
    }

    private async Task<string> ResolveCalendarIdAsync(string externalId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        if (_calendarIds.TryGetValue(externalId, out var cached))
        {
            return cached;
        }

        JsonObject? calendar = await SendAsync(HttpMethod.Get, $"me/calendars/{Escape(externalId)}?$select=id", null, cancellationToken, allowNotFound: true, allowLegacyCalendarId: true).ConfigureAwait(false);
        if (calendar == null)
        {
            JsonObject request = new() { ["inputIds"] = new JsonArray(externalId), ["sourceIdType"] = "ewsId", ["targetIdType"] = "restId" };
            JsonObject translated = (await SendAsync(HttpMethod.Post, "me/translateExchangeIds", request, cancellationToken).ConfigureAwait(false))!;
            JsonArray values = translated["value"] as JsonArray ?? throw new InvalidOperationException("Calendar ID translation returned no result.");
            if (values.Count != 1 || values[0] is not JsonObject translation || translation["error"] != null ||
                !string.Equals(translation["sourceId"]?.GetValue<string>(), externalId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unable to reconcile the saved calendar ID with Microsoft Graph.");
            }

            var translatedId = RequiredString(translation, "targetId");
            calendar = await SendAsync(HttpMethod.Get, $"me/calendars/{Escape(translatedId)}?$select=id", null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
            if (calendar == null)
            {
                throw new InvalidOperationException("The translated calendar ID could not be verified.");
            }
        }

        var id = RequiredString(calendar, "id");
        _calendarIds[externalId] = id;
        return id;
    }

    private async Task<List<JsonObject>> ReadPagesAsync(string path, CancellationToken cancellationToken)
    {
        List<JsonObject> result = [];
        HashSet<string> visited = new(StringComparer.Ordinal);
        var next = path;
        while (next != null)
        {
            if (!visited.Add(next))
            {
                throw new InvalidOperationException("Graph returned a repeated paging link.");
            }

            JsonObject page = (await SendAsync(HttpMethod.Get, next, null, cancellationToken).ConfigureAwait(false))!;
            JsonArray values = page["value"] as JsonArray ?? throw new InvalidOperationException("Graph returned an invalid collection.");
            foreach (JsonNode? item in values)
            {
                result.Add(item as JsonObject ?? throw new InvalidOperationException("Graph returned an invalid collection item."));
            }

            next = page["@odata.nextLink"]?.GetValue<string>();
            if (next != null && string.IsNullOrWhiteSpace(next))
            {
                throw new InvalidOperationException("Graph returned an invalid paging link.");
            }
        }

        return result;
    }

    private async Task<JsonObject?> SendAsync(HttpMethod method, string path, JsonObject? payload, CancellationToken cancellationToken, bool allowNotFound = false, bool allowLegacyCalendarId = false)
    {
        if (_tokenProvider == null && (_app == null || _account == null))
        {
            throw new InvalidOperationException("Repository has not been initialized.");
        }

        Uri uri = new(new Uri(GraphRoot), path);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != "graph.microsoft.com" || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) || !uri.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Graph returned an unsafe request URL.");
        }

        string token;
        try
        {
            token = _tokenProvider != null
                ? await _tokenProvider(cancellationToken).ConfigureAwait(false)
                : (await _app!.AcquireTokenSilent(MsalHelper.GraphScopes, _account!).ExecuteAsync(cancellationToken).ConfigureAwait(false)).AccessToken;
        }
        catch (MsalUiRequiredException ex)
        {
            credential.MarkTokenAsInvalid();
            throw new InvalidOperationException("Graph authentication requires user interaction.", ex);
        }

        for (var attempt = 0; ; attempt++)
        {
            using HttpRequestMessage request = new(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\", outlook.timezone=\"UTC\"");
            if (payload != null)
            {
                request.Content = JsonContent.Create(payload);
            }

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (method == HttpMethod.Get && attempt < 3 &&
                response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                var delay = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is DateTimeOffset retryDate ? retryDate - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(Math.Pow(2, attempt)));
                if (delay < TimeSpan.Zero)
                {
                    delay = TimeSpan.Zero;
                }

                if (delay > TimeSpan.FromSeconds(30))
                {
                    delay = TimeSpan.FromSeconds(30);
                }

                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var (code, requestId) = await ReadErrorDetailsAsync(response, cancellationToken).ConfigureAwait(false);
                if (allowLegacyCalendarId &&
                    response.StatusCode == HttpStatusCode.BadRequest &&
                    code is null or "BadRequest" or "ErrorInvalidIdMalformed" or "InvalidIdMalformed")
                {
                    return null;
                }

                var operation = DescribeOperation(method, uri);
                var codeDescription = code is null ? string.Empty : $"; code: {code}";
                var requestDescription = requestId is null ? string.Empty : $"; request-id: {requestId}";
                throw new HttpRequestException(
                    $"Microsoft Graph {operation} failed (HTTP {(int)response.StatusCode}{codeDescription}{requestDescription}).",
                    null,
                    response.StatusCode);
            }

            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return new JsonObject();
            }

            return await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Graph returned an empty response.");
        }
    }

    private static async Task<(string? Code, string? RequestId)> ReadErrorDetailsAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string? code = null;
        string? requestId = null;
        try
        {
            using JsonDocument document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
                {
                    var value = codeElement.GetString();
                    if (value is { Length: > 0 and <= 100 } &&
                        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                    {
                        code = value;
                    }
                }

                if (error.TryGetProperty("innerError", out var innerError) &&
                    innerError.ValueKind == JsonValueKind.Object &&
                    innerError.TryGetProperty("request-id", out var requestIdElement) &&
                    requestIdElement.ValueKind == JsonValueKind.String &&
                    Guid.TryParse(requestIdElement.GetString(), out var parsedId))
                {
                    requestId = parsedId.ToString();
                }
            }
        }
        catch (JsonException)
        {
            // Some intermediaries return non-JSON error responses.
        }

        if (requestId is null && response.Headers.TryGetValues("request-id", out var values) &&
            Guid.TryParse(values.FirstOrDefault(), out var headerId))
        {
            requestId = headerId.ToString();
        }

        return (code, requestId);
    }

    private static string DescribeOperation(HttpMethod method, Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith("/translateExchangeIds", StringComparison.OrdinalIgnoreCase))
        {
            return "ID translation";
        }

        if (path.Contains("/calendarView", StringComparison.OrdinalIgnoreCase))
        {
            return "calendar view retrieval";
        }

        if (path.Contains("/events", StringComparison.OrdinalIgnoreCase))
        {
            return method == HttpMethod.Post ? "event creation" :
                method == HttpMethod.Patch ? "event update" :
                method == HttpMethod.Delete ? "event deletion" : "event retrieval";
        }

        return path.Contains("/calendars", StringComparison.OrdinalIgnoreCase) ? "calendar retrieval" : "request";
    }

    private static string ExpandMetadata() => "$expand=" + Escape($"singleValueExtendedProperties($filter=id eq '{OriginalProperty}' or id eq '{BindingProperty}')");
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string RequiredString(JsonObject value, string property) =>
        value[property]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidOperationException($"Graph response is missing {property}.");

    private static string? GetExtendedProperty(JsonObject value, string id) =>
        (value["singleValueExtendedProperties"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(p => string.Equals(p["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))?["value"]?.GetValue<string>();

    private static CalendarEvent MapEvent(JsonObject value)
    {
        var original = GetExtendedProperty(value, OriginalProperty);
        var binding = GetExtendedProperty(value, BindingProperty);
        var isAllDay = value["isAllDay"]?.GetValue<bool>() ?? false;
        JsonArray attendees = value["attendees"] as JsonArray ?? [];
        return new CalendarEvent
        {
            Id = Guid.NewGuid(),
            ExternalId = RequiredString(value, "id"),
            Subject = value["subject"]?.GetValue<string>() ?? string.Empty,
            Body = value["body"]?["content"]?.GetValue<string>(),
            BodyType = string.Equals(value["body"]?["contentType"]?.GetValue<string>(), "html", StringComparison.OrdinalIgnoreCase) ? CalendarEventBodyType.Html : CalendarEventBodyType.Text,
            Start = ReadTime(value, "start", isAllDay),
            End = ReadTime(value, "end", isAllDay),
            Location = value["location"]?["displayName"]?.GetValue<string>(),
            IsOnlineMeeting = value["isOnlineMeeting"]?.GetValue<bool>() ?? false,
            IsMeeting = attendees.Count > 0 || value["responseStatus"]?["response"]?.GetValue<string>() is "accepted" or "tentativelyAccepted" or "declined" or "notResponded",
            IsAllDay = isAllDay,
            IsRecurring = value["type"]?.GetValue<string>() is "occurrence" or "exception" or "seriesMaster",
            Organizer = value["organizer"]?["emailAddress"]?["address"]?.GetValue<string>(),
            Status = value["showAs"]?.GetValue<string>() switch { "free" => EventStatus.Free, "tentative" => EventStatus.Tentative, "oof" => EventStatus.OutOfOffice, "workingElsewhere" => EventStatus.WorkingElsewhere, _ => EventStatus.Busy },
            RsvpStatus = value["responseStatus"]?["response"]?.GetValue<string>() switch { "accepted" => RsvpResponse.Yes, "tentativelyAccepted" => RsvpResponse.Maybe, "declined" => RsvpResponse.No, _ => RsvpResponse.None },
            IsPrivate = value["sensitivity"]?.GetValue<string>() is "private" or "personal" or "confidential",
            RequiredAttendees = ReadAttendees(attendees, "required"),
            OptionalAttendees = ReadAttendees(attendees, "optional"),
            Categories = value["categories"] is JsonArray categories && categories.Count > 0 ? string.Join(", ", categories.Select(c => c!.GetValue<string>())) : null,
            HasAttachments = value["hasAttachments"]?.GetValue<bool>() ?? false,
            ReminderMinutesBeforeStart = value["isReminderOn"]?.GetValue<bool>() == true ? value["reminderMinutesBeforeStart"]?.GetValue<int>() : null,
            OriginalEventId = original?.StartsWith(GraphIdPrefix, StringComparison.Ordinal) == true ? original[GraphIdPrefix.Length..] : original,
            OriginalEventIdIsLegacy = !string.IsNullOrWhiteSpace(original) && !original.StartsWith(GraphIdPrefix, StringComparison.Ordinal),
            SourceCalendarBindingId = Guid.TryParse(binding, out Guid bindingId) ? bindingId : null
        };
    }

    private static List<string> ReadAttendees(JsonArray attendees, string type) =>
        attendees.OfType<JsonObject>().Where(a => string.Equals(a["type"]?.GetValue<string>(), type, StringComparison.OrdinalIgnoreCase))
            .Select(a => a["emailAddress"]?["address"]?.GetValue<string>())
            .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!).ToList();

    private static DateTime ReadTime(JsonObject value, string property, bool allDay)
    {
        JsonObject time = value[property] as JsonObject ?? throw new InvalidOperationException($"Graph response is missing {property}.");
        var date = DateTime.Parse(RequiredString(time, "dateTime"), CultureInfo.InvariantCulture, DateTimeStyles.None);
        if (!string.Equals(RequiredString(time, "timeZone"), "UTC", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Graph returned an unexpected event time zone.");
        }

        var utc = DateTime.SpecifyKind(date, DateTimeKind.Utc);
        if (!allDay)
        {
            return utc.ToLocalTime();
        }

        var originalZone = value["originalStartTimeZone"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(originalZone))
        {
            throw new InvalidOperationException("Graph returned an all-day event without its original time zone.");
        }

        try { return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById(originalZone)).Date, DateTimeKind.Unspecified); }
        catch (TimeZoneNotFoundException ex) { throw new InvalidOperationException("Unable to resolve the all-day event time zone.", ex); }
        catch (InvalidTimeZoneException ex) { throw new InvalidOperationException("Unable to resolve the all-day event time zone.", ex); }
    }

    private static JsonObject CreatePayload(CalendarEvent value)
    {
        if (value.OriginalEventIdIsLegacy)
        {
            throw new InvalidOperationException("Legacy identifiers must be reconciled before writing copied-event metadata.");
        }

        JsonArray attendees = [];
        foreach (var address in value.RequiredAttendees.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            attendees.Add(Attendee(address, "required"));
        }

        foreach (var address in value.OptionalAttendees.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            attendees.Add(Attendee(address, "optional"));
        }

        JsonArray categories = [];
        foreach (var category in (value.Categories ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            categories.Add(category);
        }

        JsonObject result = new()
        {
            ["subject"] = value.Subject,
            ["body"] = new JsonObject { ["contentType"] = value.BodyType == CalendarEventBodyType.Html ? "html" : "text", ["content"] = value.Body ?? string.Empty },
            ["start"] = WriteTime(value.Start, value.IsAllDay),
            ["end"] = WriteTime(value.End, value.IsAllDay),
            ["isAllDay"] = value.IsAllDay,
            ["location"] = new JsonObject { ["displayName"] = value.Location ?? string.Empty },
            ["showAs"] = value.Status switch { EventStatus.Free => "free", EventStatus.Tentative => "tentative", EventStatus.OutOfOffice => "oof", EventStatus.WorkingElsewhere => "workingElsewhere", _ => "busy" },
            ["sensitivity"] = value.IsPrivate ? "private" : "normal",
            ["categories"] = categories,
            ["attendees"] = attendees,
            ["isReminderOn"] = value.ReminderMinutesBeforeStart.HasValue,
            ["reminderMinutesBeforeStart"] = value.ReminderMinutesBeforeStart ?? 0
        };
        if (value.IsCopiedEvent)
        {
            if (!value.SourceCalendarBindingId.HasValue)
            {
                throw new InvalidOperationException("Copied events require a source binding ID.");
            }

            result["singleValueExtendedProperties"] = new JsonArray(
                new JsonObject { ["id"] = OriginalProperty, ["value"] = GraphIdPrefix + value.OriginalEventId },
                new JsonObject { ["id"] = BindingProperty, ["value"] = value.SourceCalendarBindingId.Value.ToString() });
        }

        return result;
    }

    private static JsonObject Attendee(string address, string type) => new() { ["type"] = type, ["emailAddress"] = new JsonObject { ["address"] = address } };
    private static JsonObject WriteTime(DateTime time, bool allDay) => new()
    {
        ["dateTime"] = (allDay ? time.Date : time.ToUniversalTime()).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        ["timeZone"] = "UTC"
    };
}
