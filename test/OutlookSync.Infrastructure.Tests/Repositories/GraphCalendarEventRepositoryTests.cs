using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.ValueObjects;
using OutlookSync.Infrastructure.Repositories;

namespace OutlookSync.Infrastructure.Tests.Repositories;

public class GraphCalendarEventRepositoryTests
{
    private const string OriginalProperty = "String {C11FF724-AA03-4555-9952-8FA248A11C3E} Name OriginalEventId";
    private const string BindingProperty = "String {C11FF724-AA03-4555-9952-8FA248A11C3E} Name SourceCalendarBindingId";

    [Fact]
    public async Task EventExistsAsync_UsesCalendarScopedImmutableLookupOutsideTimeWindow()
    {
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/events/", StringComparison.Ordinal))
                return Json("""{"id":"calendar"}""");
            Assert.EndsWith("/me/calendars/calendar/events/event-id", request.RequestUri.AbsolutePath);
            Assert.DoesNotContain("startDateTime", request.RequestUri.Query);
            Assert.Contains("IdType=\"ImmutableId\"", request.Headers.GetValues("Prefer").Single());
            return Json("""{"id":"event-id"}""");
        });

        Assert.True(await repository.EventExistsAsync("event-id", "calendar"));
    }

    [Fact]
    public async Task EventExistsAsync_EventNotFound_ReturnsFalse()
    {
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.AbsolutePath.Contains("/events/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json("""{"id":"calendar"}"""));

        Assert.False(await repository.EventExistsAsync("missing", "calendar"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task EventExistsAsync_LookupFailure_ThrowsRatherThanReportingAbsence(HttpStatusCode status)
    {
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.AbsolutePath.Contains("/events/", StringComparison.Ordinal)
                ? new HttpResponseMessage(status)
                : Json("""{"id":"calendar"}"""));

        await Assert.ThrowsAsync<HttpRequestException>(() => repository.EventExistsAsync("event-id", "calendar"));
    }

    [Fact]
    public async Task EventExistsAsync_UnexpectedIdentifier_FailsClosed()
    {
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.AbsolutePath.Contains("/events/", StringComparison.Ordinal)
                ? Json("""{"id":"different-id"}""")
                : Json("""{"id":"calendar"}"""));

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.EventExistsAsync("event-id", "calendar"));
    }

    [Fact]
    public async Task GetCopiedEventsAsync_LegacyMetadataOnLaterPage_ReturnsFlaggedIdentifiers()
    {
        Guid binding = Guid.NewGuid();
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
        {
            requests++;
            if (requests == 1) return Json("""{"id":"calendar"}""");
            if (requests == 2) return Json("""{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendars/calendar/events?$skiptoken=next"}""");
            return Json(new JsonObject { ["value"] = new JsonArray(Event("copy", "legacy-ews-id", binding)) }.ToJsonString());
        });

        CalendarEvent copy = Assert.Single(await repository.GetCopiedEventsAsync(binding, "calendar"));
        Assert.True(copy.OriginalEventIdIsLegacy);
        Assert.Equal("legacy-ews-id", copy.OriginalEventId);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task TranslateLegacyEventIdsAsync_BatchesInSourceMailboxAndReturnsCompleteMapping()
    {
        List<int> batchSizes = [];
        GraphCalendarEventRepository repository = CreateRepository((request, body) =>
        {
            Assert.EndsWith("/me/translateExchangeIds", request.RequestUri!.AbsolutePath);
            JsonObject payload = JsonNode.Parse(body!)!.AsObject();
            Assert.Equal("ewsId", payload["sourceIdType"]!.GetValue<string>());
            Assert.Equal("restImmutableEntryId", payload["targetIdType"]!.GetValue<string>());
            JsonArray inputs = payload["inputIds"]!.AsArray();
            batchSizes.Add(inputs.Count);
            JsonArray results = [];
            foreach (JsonNode? input in inputs.Reverse())
            {
                string id = input!.GetValue<string>();
                results.Add(new JsonObject { ["sourceId"] = id, ["targetId"] = "graph-" + id });
            }
            return Json(new JsonObject { ["value"] = results }.ToJsonString());
        });
        string[] ids = Enumerable.Range(0, 1001).Select(i => $"ews-{i}").ToArray();

        IReadOnlyDictionary<string, string> mapping = await repository.TranslateLegacyEventIdsAsync(ids);

        Assert.Equal([1000, 1], batchSizes);
        Assert.Equal(1001, mapping.Count);
        Assert.Equal("graph-ews-1000", mapping["ews-1000"]);
    }

    [Fact]
    public async Task TranslateLegacyEventIdsAsync_NotFound_OmitsOnlyTheUntranslatableId()
    {
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
            Json("""{"value":[{"sourceId":"one","errorDetails":{"code":"NotFound"}},{"sourceId":"two","targetId":"graph-two"}]}"""));

        var mapping = await repository.TranslateLegacyEventIdsAsync(["one", "two"]);

        Assert.Single(mapping);
        Assert.Equal("graph-two", mapping["two"]);
        Assert.False(mapping.ContainsKey("one"));
    }

    [Theory]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"two","error":{"code":"ErrorItemNotFound"}}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"same"},{"sourceId":"two","targetId":"same"}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"unexpected","targetId":"graph-two"}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"one","targetId":"graph-two"}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"two","targetId":""}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","errorDetails":{"code":"NotFound"}},{"sourceId":"one","targetId":"graph-one"}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"two","errorDetails":{"code":"Forbidden"}}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"two"}]}""")]
    [InlineData("""{"value":[{"sourceId":"one","targetId":"graph-one"},{"sourceId":"two","targetId":"graph-two","errorDetails":{"code":"NotFound"}}]}""")]
    public async Task TranslateLegacyEventIdsAsync_IncompleteOrAmbiguousResult_FailsClosed(string response)
    {
        GraphCalendarEventRepository repository = CreateRepository((_, _) => Json(response));

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.TranslateLegacyEventIdsAsync(["one", "two"]));
    }

    [Fact]
    public async Task GetCopiedEventsAsync_GraphMetadata_MapsOriginalAndRejectsDuplicates()
    {
        Guid binding = Guid.NewGuid();
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.Query.Contains("$select=id", StringComparison.Ordinal)
                ? Json("""{"id":"calendar"}""")
                : Json(new JsonObject { ["value"] = new JsonArray(Event("copy1", "GraphImmutableId:source", binding), Event("copy2", "GraphImmutableId:source", binding)) }.ToJsonString()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.GetCopiedEventsAsync(binding, "calendar"));
    }

    [Fact]
    public async Task GetCopiedEventsAsync_MissingBinding_FailsClosed()
    {
        JsonObject item = Event("copy", "legacy", Guid.NewGuid());
        item["singleValueExtendedProperties"]!.AsArray().RemoveAt(1);
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.Query.Contains("$select=id", StringComparison.Ordinal)
                ? Json("""{"id":"calendar"}""")
                : Json(new JsonObject { ["value"] = new JsonArray(item) }.ToJsonString()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.GetCopiedEventsAsync(Guid.NewGuid(), "calendar"));
    }

    [Fact]
    public async Task GetAllAsync_TranslatesAndVerifiesLegacyCalendarId()
    {
        List<string> paths = [];
        GraphCalendarEventRepository repository = CreateRepository((request, body) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                var payload = JsonNode.Parse(body!)!.AsObject();
                Assert.Equal("ewsId", payload["sourceIdType"]!.GetValue<string>());
                Assert.Equal("restId", payload["targetIdType"]!.GetValue<string>());
            }
            return paths.Count switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.NotFound),
                2 => Json("""{"value":[{"sourceId":"ews-calendar","targetId":"graph-calendar"}]}"""),
                3 => Json("""{"id":"graph-calendar"}"""),
                _ => Json("""{"value":[]}""")
            };
        });

        Assert.Empty(await repository.GetAllAsync("ews-calendar"));
        Assert.EndsWith("/translateExchangeIds", paths[1]);
        Assert.EndsWith("/calendars/graph-calendar", paths[2]);
        Assert.EndsWith("/calendars/graph-calendar/calendarView", paths[3]);
    }

    [Fact]
    public async Task GetAllAsync_UntranslatableCalendarId_FailsClosed()
    {
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
        {
            requests++;
            return requests == 1
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json("""{"value":[{"sourceId":"legacy","error":{"code":"ErrorInvalidIdMalformed"}}]}""");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.GetAllAsync("legacy"));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task GetAllAsync_TranslationForDifferentCalendar_FailsClosed()
    {
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
        {
            requests++;
            return requests == 1
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json("""{"value":[{"sourceId":"other-calendar","targetId":"graph-calendar"}]}""");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.GetAllAsync("ews-calendar"));
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("BadRequest")]
    [InlineData("ErrorInvalidIdMalformed")]
    [InlineData("InvalidIdMalformed")]
    public async Task GetAllAsync_MalformedLegacyCalendarId_TranslatesAndVerifies(string code)
    {
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
        {
            requests++;
            return requests switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(new JsonObject { ["error"] = new JsonObject { ["code"] = code } }.ToJsonString(), Encoding.UTF8, "application/json")
                },
                2 => Json("""{"value":[{"sourceId":"ews-calendar","targetId":"graph-calendar"}]}"""),
                3 => Json("""{"id":"graph-calendar"}"""),
                _ => Json("""{"value":[]}""")
            };
        });

        Assert.Empty(await repository.GetAllAsync("ews-calendar"));
        Assert.Equal(4, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "ErrorInvalidRequest")]
    [InlineData(HttpStatusCode.Forbidden, "ErrorAccessDenied")]
    [InlineData(HttpStatusCode.TooManyRequests, "TooManyRequests")]
    public async Task GetAllAsync_OtherCalendarErrors_DoNotAttemptTranslation(HttpStatusCode status, string code)
    {
        int translations = 0;
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
        {
            if (request.Method == HttpMethod.Post) translations++;
            HttpResponseMessage response = new(status)
            {
                Content = new StringContent(new JsonObject { ["error"] = new JsonObject { ["code"] = code } }.ToJsonString(), Encoding.UTF8, "application/json")
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => repository.GetAllAsync("calendar"));
        Assert.Equal(0, translations);
    }

    [Fact]
    public async Task GetAllAsync_GraphError_ReportsOperationCodeAndRequestIdWithoutSensitiveData()
    {
        var requestId = Guid.NewGuid();
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith("/calendarView", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        new JsonObject
                        {
                            ["error"] = new JsonObject
                            {
                                ["code"] = "ErrorInvalidRequest",
                                ["message"] = "secret calendar data",
                                ["innerError"] = new JsonObject { ["request-id"] = requestId.ToString() }
                            }
                        }.ToJsonString(),
                        Encoding.UTF8, "application/json")
                }
                : Json("""{"id":"private-calendar-id"}"""));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => repository.GetAllAsync("private-calendar-id"));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Contains("calendar view retrieval", exception.Message);
        Assert.Contains("ErrorInvalidRequest", exception.Message);
        Assert.Contains(requestId.ToString(), exception.Message);
        Assert.DoesNotContain("secret calendar data", exception.Message);
        Assert.DoesNotContain("private-calendar-id", exception.Message);
    }

    [Fact]
    public async Task GetAvailableCalendarsAsync_InvalidErrorBody_StillReportsStatusAndOperation()
    {
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("sensitive non-JSON response", Encoding.UTF8, "text/plain")
            });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => repository.GetAvailableCalendarsAsync());

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Contains("calendar retrieval", exception.Message);
        Assert.DoesNotContain("sensitive non-JSON response", exception.Message);
    }

    [Fact]
    public async Task GetAllAsync_UnsafeErrorCode_DoesNotExposeResponse()
    {
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":"sensitive secret","message":"private"}}""", Encoding.UTF8, "application/json")
            });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => repository.GetAllAsync("calendar"));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.DoesNotContain("sensitive", exception.Message);
        Assert.DoesNotContain("private", exception.Message);
    }

    [Fact]
    public async Task GetAllAsync_MapsPagedTimesAndGraphMetadata()
    {
        Guid binding = Guid.NewGuid();
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
        {
            Assert.Contains("IdType=\"ImmutableId\"", request.Headers.GetValues("Prefer").Single());
            requests++;
            if (requests == 1) return Json("""{"id":"calendar"}""");
            if (requests == 2) return Json(new JsonObject { ["value"] = new JsonArray(Event("copy", "GraphImmutableId:source", binding)), ["@odata.nextLink"] = "https://graph.microsoft.com/v1.0/next" }.ToJsonString());
            return Json("""{"value":[]}""");
        });

        IReadOnlyList<CalendarEvent> result = await repository.GetAllAsync("calendar");

        CalendarEvent item = Assert.Single(result);
        Assert.Equal("source", item.OriginalEventId);
        Assert.Equal(binding, item.SourceCalendarBindingId);
        Assert.Equal(new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc).ToLocalTime(), item.Start);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task GetAllAsync_AllDayEvent_UsesOriginalCalendarDates()
    {
        JsonObject item = Event("event", "GraphImmutableId:source", Guid.NewGuid());
        item["isAllDay"] = true;
        item["originalStartTimeZone"] = "Eastern Standard Time";
        item["start"]!["dateTime"] = "2026-03-08T05:00:00";
        item["end"]!["dateTime"] = "2026-03-09T04:00:00";
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
            request.RequestUri!.Query.Contains("$select=id", StringComparison.Ordinal)
                ? Json("""{"id":"calendar"}""")
                : Json(new JsonObject { ["value"] = new JsonArray(item) }.ToJsonString()));

        CalendarEvent result = Assert.Single(await repository.GetAllAsync("calendar"));

        Assert.Equal(new DateTime(2026, 3, 8), result.Start);
        Assert.Equal(new DateTime(2026, 3, 9), result.End);
    }

    [Fact]
    public async Task GetAvailableCalendarsAsync_RejectsUntrustedPagingLink()
    {
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((request, _) =>
        {
            requests++;
            return Json("""{"value":[],"@odata.nextLink":"https://example.com/steal"}""");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.GetAvailableCalendarsAsync());
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task GetAvailableCalendarsAsync_RetriesThrottledPage()
    {
        int requests = 0;
        GraphCalendarEventRepository repository = CreateRepository((_, _) =>
        {
            requests++;
            if (requests > 1) return Json("""{"value":[]}""");
            HttpResponseMessage response = new(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        });

        Assert.Empty(await repository.GetAvailableCalendarsAsync());
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task AddAsync_WritesMetadataAndAllDayDates()
    {
        Guid binding = Guid.NewGuid();
        JsonObject? payload = null;
        GraphCalendarEventRepository repository = CreateRepository((request, body) =>
        {
            if (request.Method == HttpMethod.Get) return Json("""{"id":"calendar"}""");
            payload = JsonNode.Parse(body!)!.AsObject();
            return Json("""{"id":"created"}""");
        });
        CalendarEvent calendarEvent = new()
        {
            Id = Guid.NewGuid(), Subject = "All day", Start = new DateTime(2026, 3, 29), End = new DateTime(2026, 3, 30),
            IsAllDay = true, OriginalEventId = "source", SourceCalendarBindingId = binding
        };

        await repository.AddAsync(calendarEvent, "calendar");

        Assert.Equal("created", calendarEvent.ExternalId);
        Assert.Equal("2026-03-29T00:00:00.0000000", payload!["start"]!["dateTime"]!.GetValue<string>());
        Assert.Equal("UTC", payload["start"]!["timeZone"]!.GetValue<string>());
        Assert.Equal("GraphImmutableId:source", payload["singleValueExtendedProperties"]![0]!["value"]!.GetValue<string>());
    }

    private static GraphCalendarEventRepository CreateRepository(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) =>
        new(new Credential { FriendlyName = "test" }, new HttpClient(new StubHandler(handler)), _ => Task.FromResult("token"));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static JsonObject Event(string id, string original, Guid binding) => new()
    {
        ["id"] = id, ["subject"] = "event",
        ["start"] = new JsonObject { ["dateTime"] = "2026-01-02T12:00:00", ["timeZone"] = "UTC" },
        ["end"] = new JsonObject { ["dateTime"] = "2026-01-02T13:00:00", ["timeZone"] = "UTC" },
        ["singleValueExtendedProperties"] = new JsonArray(
            new JsonObject { ["id"] = OriginalProperty, ["value"] = original },
            new JsonObject { ["id"] = BindingProperty, ["value"] = binding.ToString() })
    };

    private sealed class StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return handler(request, body);
        }
    }
}
