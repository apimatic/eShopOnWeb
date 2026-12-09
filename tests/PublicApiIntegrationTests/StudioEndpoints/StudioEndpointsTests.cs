using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox through the real SDK: the credentials come from the
/// Mindbody:* settings (user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTests
{
    // ISO-8601 date-time with a UTC offset
    private static readonly Regex WithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private static readonly TimeZoneInfo SiteZone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    /// <summary>The sandbox site is in America/Los_Angeles: the offset must be the site's offset at that instant, not the host's.</summary>
    private static void AssertSiteOffset(string iso)
    {
        Assert.IsTrue(WithOffset.IsMatch(iso), iso);
        var t = DateTimeOffset.Parse(iso);
        Assert.AreEqual(SiteZone.GetUtcOffset(t), t.Offset, iso);
    }

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper(string name = "demouser-5a1768@microsoft.com") => ClientFor(ApiTokenHelper.CreateTokenFor(name));
    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetsAndNothingInThePast()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.IsTrue(items.Count > 0, "the sandbox has classes in the next 8 days");
        foreach (var item in items)
        {
            var start = item.GetProperty("startTime").GetString()!;
            var end = item.GetProperty("endTime").GetString()!;
            AssertSiteOffset(start);
            AssertSiteOffset(end);
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow, "past classes are not offered");
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassRangeIsValidated()
    {
        var response = await Shopper().GetAsync("/api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await Json(response);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("Message").GetString()));
    }

    [TestMethod]
    public async Task ListsSessionTimesForEveryDayInTheRange()
    {
        var from = DateTime.UtcNow.Date.AddDays(2);
        var to = from.AddDays(2);
        var response = await Shopper().GetAsync($"/api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.IsTrue(items.Count > 0);
        foreach (var item in items)
        {
            var start = item.GetProperty("startTime").GetString()!;
            AssertSiteOffset(start);
            AssertSiteOffset(item.GetProperty("endTime").GetString()!);
        }
        var days = items.Select(i => DateTimeOffset.Parse(i.GetProperty("startTime").GetString()!).DateTime.Date).Distinct().Count();
        Assert.AreEqual(3, days, "each day of the range has the same grid of start times");
    }

    [TestMethod]
    public async Task SessionTimesRejectUnknownSessionType()
    {
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("/api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("/api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        Assert.IsTrue(body.GetProperty("items").GetArrayLength() > 0);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = Shopper($"studio-test-{Guid.NewGuid():N}@example.com");
        var list = await Json(await shopper.GetAsync("/api/studio/classes"));
        var classId = list.GetProperty("items").EnumerateArray().First().GetProperty("id").GetInt32();
        var response = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await Json(response)).GetProperty("Message").GetString(), "homeLocationId");
    }

    [TestMethod]
    public async Task BookingARetryAndCancellingAreAllSuccessesForTheOwnerOnly()
    {
        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        var shopper = Shopper(name);

        var list = await Json(await shopper.GetAsync("/api/studio/classes?from=" + DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd") + "&to=" + DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd")));
        var cls = list.GetProperty("items").EnumerateArray().First(i => i.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && i.GetProperty("spotsLeft").GetInt32() > 2);
        var classId = cls.GetProperty("id").GetInt32();

        var details = new
        {
            classId,
            homeLocationId = 1,
            firstName = "Studio",
            lastName = "Tester",
            streetAddress = "1 Test Street",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-05",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        // a legal referral source is required
        var bad = await shopper.PostAsJsonAsync("/api/studio/class-bookings", details with { referredBy = "Not a source" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);

        var first = await shopper.PostAsJsonAsync("/api/studio/class-bookings", details);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        AssertSiteOffset(booking.GetProperty("startTime").GetString()!);

        // the app resends: still a success, the same booking, no second place taken
        var again = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // someone else's booking cannot be cancelled
        var other = await Shopper($"other-{Guid.NewGuid():N}@example.com").DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancel = await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);

        // the front desk can book the same shopper again, with no details: the client already exists
        var desk = await Admin().PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = name, classId });
        Assert.AreEqual(HttpStatusCode.Created, desk.StatusCode, await desk.Content.ReadAsStringAsync());
        var deskBooking = await Json(desk);
        var cleanup = await shopper.DeleteAsync($"/api/studio/class-bookings/{deskBooking.GetProperty("bookingId").GetInt64()}");
        Assert.AreEqual(HttpStatusCode.OK, cleanup.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsAndNeedsAKnownClass()
    {
        var forbidden = await Shopper().PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var missing = await Admin().PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 2000000000 });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [TestMethod]
    public async Task BooksAndCancelsAOneToOneSession()
    {
        // find times the studio really offers, straight from the sandbox
        var site = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID")!;
        var sdk = new MindbodyPublicApi.MindbodyPublicApiClient(new HttpClient(), new MindbodyPublicApi.MindbodyPublicApiClientOptions
        {
            ApiKey = Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
        });
        var issued = await sdk.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
        {
            SiteId = site,
            Body = new MindbodyPublicApi.Models.IssueRequest
            {
                Username = Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
                Password = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
            },
        });
        var from = DateTimeOffset.UtcNow.AddDays(2);
        var offers = await sdk.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
        {
            SiteId = site,
            Authorization = issued.AccessToken!,
            RequestSessionTypeIds = [200],
            RequestStartDate = from,
            RequestEndDate = from.AddDays(1),
            RequestLimit = 10,
        });

        var shopper = Shopper($"studio-test-{Guid.NewGuid():N}@example.com");
        object Body(MindbodyPublicApi.Models.Availability offer, DateTimeOffset start) => new
        {
            sessionTypeId = 200,
            locationId = offer.Location!.Id,
            staffId = offer.Staff!.Id,
            startTime = start,
            homeLocationId = 1,
            firstName = "Studio",
            lastName = "Tester",
            streetAddress = "1 Test Street",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-05",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        // a time nobody offers is refused with a reason
        var first0 = offers.Availabilities!.First();
        var wall0 = first0.StartDateTime!.Value.DateTime;
        var odd = new DateTimeOffset(wall0.AddMinutes(-7), SiteZone.GetUtcOffset(wall0));
        var notOffered = await shopper.PostAsJsonAsync("/api/studio/appointment-bookings", Body(first0, odd));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, notOffered.StatusCode, await notOffered.Content.ReadAsStringAsync());

        // the sandbox's own data can leave an offered slot already taken: try the offered starts until one is free
        HttpResponseMessage? created = null;
        object? sent = null;
        foreach (var offer in offers.Availabilities!.Take(8))
        {
            for (var minutes = 0; minutes < 55 && created is not { IsSuccessStatusCode: true }; minutes += 15)
            {
                var wall = offer.StartDateTime!.Value.DateTime.AddMinutes(minutes);
                sent = Body(offer, new DateTimeOffset(wall, SiteZone.GetUtcOffset(wall)));
                created = await shopper.PostAsJsonAsync("/api/studio/appointment-bookings", sent);
            }
            if (created is { IsSuccessStatusCode: true }) break;
        }
        Assert.IsNotNull(created);
        Assert.AreEqual(HttpStatusCode.Created, created!.StatusCode, await created.Content.ReadAsStringAsync());
        var bookingId = (await Json(created)).GetProperty("bookingId").GetInt64();

        var again = await shopper.PostAsJsonAsync("/api/studio/appointment-bookings", sent);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/appointment-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }

    /// <summary>Lets the request reach the real sandbox, then drops the connection before the answer is read once:
    /// the booking is made but the app never hears so.</summary>
    private sealed class DropAnswerOnce : DelegatingHandler
    {
        private int _dropped;
        public DropAnswerOnce() : base(new SocketsHttpHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass", StringComparison.OrdinalIgnoreCase)
                && System.Threading.Interlocked.Exchange(ref _dropped, 1) == 0)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task ABookingWhoseAnswerIsLostIsSettledNotReportedAsAFailure()
    {
        await using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(services =>
                Microsoft.Extensions.DependencyInjection.HttpClientBuilderExtensions.ConfigurePrimaryHttpMessageHandler(
                    Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions.AddHttpClient(
                        services, MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName),
                    () => new DropAnswerOnce())));

        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        var shopper = factory.CreateClient();
        shopper.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateTokenFor(name));

        var list = await Json(await shopper.GetAsync("/api/studio/classes?from=" + DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd") + "&to=" + DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd")));
        var classId = list.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && i.GetProperty("spotsLeft").GetInt32() > 2).GetProperty("id").GetInt32();

        var response = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new
        {
            classId,
            homeLocationId = 1,
            firstName = "Studio",
            lastName = "Tester",
            streetAddress = "1 Test Street",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-05",
            mobilePhone = "8055550123",
            referredBy = "Google",
        });

        // the studio did book it, so the app says so
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = (await Json(response)).GetProperty("bookingId").GetInt64();

        var cancel = await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
    }
}
