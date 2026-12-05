using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Exercises the studio endpoints end to end through the real SDK client. The only fake is the network below the SDK
/// (an HttpMessageHandler standing in for api.mindbodyonline.com) so that retries, replays and token expiry can be
/// driven deterministically; the live sandbox is covered by the manual run described in the plan.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private sealed class MutableClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeMindbody : HttpMessageHandler
    {
        public TimeProvider Clock = TimeProvider.System;
        public ConcurrentBag<string> Calls { get; } = new();
        public int TokensIssued;
        public int ClassBookings;
        public int ClassRemovals;
        public int ClientsCreated;
        public volatile bool FailBookingConnection;
        public string? LastStaffAuth;

        public int Count(string path) => Calls.Count(c => c == path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/public/v6/", "");
            Calls.Add(path);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            string json;
            switch (path)
            {
                case "usertoken/issue":
                    Interlocked.Increment(ref TokensIssued);
                    json = $$"""{"TokenType":"Bearer","AccessToken":"tok-{{TokensIssued}}","Expires":"{{Clock.GetUtcNow().AddDays(1).UtcDateTime:O}}"}""";
                    break;
                case "site/sites":
                    json = """{"Sites":[{"Id":-99,"TimeZone":"America/New_York"}]}""";
                    break;
                case "class/classes":
                    json = """
                    {"PaginationResponse":{"RequestedLimit":100,"RequestedOffset":0,"PageSize":4,"TotalResults":4},"Classes":[
                     {"Id":1,"StartDateTime":"2026-12-08T09:00:00","EndDateTime":"2026-12-08T10:00:00","IsCanceled":false,"Active":true,"IsAvailable":true,"MaxCapacity":10,"TotalBooked":2,"ClassDescription":{"Id":1,"Name":"Yoga"}},
                     {"Id":2,"StartDateTime":"2026-12-08T11:00:00","EndDateTime":"2026-12-08T12:00:00","IsCanceled":true,"Active":true,"IsAvailable":true,"MaxCapacity":10,"TotalBooked":0},
                     {"Id":3,"StartDateTime":"2026-12-08T13:00:00","EndDateTime":"2026-12-08T14:00:00","IsCanceled":false,"Active":true,"IsAvailable":true,"MaxCapacity":5,"TotalBooked":5},
                     {"Id":4,"StartDateTime":"2026-12-08T15:00:00","EndDateTime":"2026-12-08T16:00:00","IsCanceled":false,"Active":false,"IsAvailable":true,"MaxCapacity":5,"TotalBooked":0}]}
                    """;
                    break;
                case "site/locations":
                    json = """{"PaginationResponse":{"TotalResults":1},"Locations":[{"Id":1,"Name":"Main"}]}""";
                    break;
                case "client/clientreferraltypes":
                    json = """{"ReferralTypes":["Friend","Web"]}""";
                    break;
                case "client/addclient":
                    Interlocked.Increment(ref ClientsCreated);
                    json = """{"Client":{"Id":"100000001","UniqueId":1},"Status":"Success"}""";
                    break;
                case "class/addclienttoclass":
                    LastStaffAuth = request.Headers.Authorization?.ToString();
                    if (FailBookingConnection) throw new HttpRequestException("connection reset");
                    Interlocked.Increment(ref ClassBookings);
                    json = """{"Visit":{"Id":555,"ClassId":1,"ClientId":"100000001"}}""";
                    break;
                case "class/removeclientfromclass":
                    Interlocked.Increment(ref ClassRemovals);
                    json = """{"Class":{"Id":1}}""";
                    break;
                case "site/sessiontypes":
                    json = """{"PaginationResponse":{"TotalResults":1},"SessionTypes":[{"Id":1,"Name":"PT","Type":"Appointment","DefaultTimeLength":45}]}""";
                    break;
                case "appointment/activesessiontimes":
                    json = """{"PaginationResponse":{"TotalResults":2},"ActiveSessionTimes":["09:00:00","10:30:00"],"SessionTypeActiveSessionTimes":[{"SessionTypeId":1,"ActiveSessionTimes":["09:00:00","10:30:00"]}]}""";
                    break;
                case "client/clientschedule":
                    json = ClassBookings > 0
                        ? """{"PaginationResponse":{"TotalResults":1},"Visits":[{"Id":555,"ClassId":1,"ClientId":"100000001"}]}"""
                        : """{"PaginationResponse":{"TotalResults":0},"Visits":[]}""";
                    break;
                case "staff/staff":
                    json = """{"PaginationResponse":{"TotalResults":1},"StaffMembers":[{"Id":7,"FirstName":"Sam","LastName":"Coach","Email":"sam@example.test","MobilePhone":"555-0100","City":"Town"}]}""";
                    break;
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"Error":{"Message":"unexpected call","Code":"Test"}}""", Encoding.UTF8, "application/json")
                    };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static (WebApplicationFactory<Program> App, FakeMindbody Fake, MutableClock Clock) NewApp()
    {
        var clock = new MutableClock();
        var fake = new FakeMindbody { Clock = clock };
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.AddSingleton<TimeProvider>(clock);
            s.AddHttpClient(nameof(MindbodyPublicApiClient)).ConfigurePrimaryHttpMessageHandler(() => fake);
        }));
        return (app, fake, clock);
    }

    /// <summary>A brand-new shopper, so tests do not share studio clients or bookings through the in-memory DB.</summary>
    private static async Task<string> NewShopperTokenAsync(WebApplicationFactory<Program> app)
    {
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.eShopWeb.Infrastructure.Identity.ApplicationUser>>();
        var name = $"shopper-{Guid.NewGuid():N}@example.test";
        var result = await users.CreateAsync(new Microsoft.eShopWeb.Infrastructure.Identity.ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(result.Succeeded);
        return ApiTokenHelper.CreateToken(name, System.Array.Empty<string>());
    }

    private static HttpClient As(WebApplicationFactory<Program> app, string token)
    {
        var c = app.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static readonly object FirstBooking = new
    {
        classId = 1, homeLocationId = 1, streetAddress = "1 Main St", city = "Town", state = "NY", postalCode = "10001",
        birthDate = "1990-05-17", mobilePhone = "5550100", referredBy = "Friend",
    };

    [TestMethod]
    public async Task ClassesShowOnlyAttendableClassesWithOffsetTimes()
    {
        var (app, fake, _) = NewApp();
        var client = As(app, await NewShopperTokenAsync(app));

        var response = await client.GetAsync("api/studio/classes?from=2026-12-08&to=2026-12-09");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.AreEqual(1, classes.GetArrayLength(), doc.RootElement.ToString());   // cancelled, full and inactive classes are not offered
        Assert.AreEqual("2026-12-08T09:00:00-05:00", classes[0].GetProperty("startTime").GetString());
        Assert.AreEqual("2026-12-08T10:00:00-05:00", classes[0].GetProperty("endTime").GetString());
        Assert.IsTrue(fake.Count("site/sites") >= 1);
    }

    [TestMethod]
    public async Task ClassesRejectReversedRange()
    {
        var (app, _, _) = NewApp();
        var response = await As(app, await NewShopperTokenAsync(app)).GetAsync("api/studio/classes?from=2026-12-09&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsNewClientDetails()
    {
        var (app, fake, _) = NewApp();
        var response = await As(app, await NewShopperTokenAsync(app)).PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "streetAddress");
        Assert.AreEqual(0, fake.ClientsCreated);
    }

    [TestMethod]
    public async Task RetriedBookingBooksOnceAndStillSucceeds()
    {
        var (app, fake, _) = NewApp();
        var client = As(app, await NewShopperTokenAsync(app));

        var first = await client.PostAsJsonAsync("api/studio/class-bookings", FirstBooking);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var again = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });   // the app resends
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());

        Assert.AreEqual(1, fake.ClientsCreated);
        Assert.AreEqual(1, fake.ClassBookings);
        StringAssert.Contains(await again.Content.ReadAsStringAsync(), "555");
    }

    [TestMethod]
    public async Task CancelIsOwnedAndRepeatable()
    {
        var (app, fake, _) = NewApp();
        var shopper = As(app, await NewShopperTokenAsync(app));
        Assert.AreEqual(HttpStatusCode.Created, (await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBooking)).StatusCode);

        // someone else's (unknown) booking id looks like it does not exist
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/999")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(app, ApiTokenHelper.GetAdminUserToken()).DeleteAsync("api/studio/class-bookings/555")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync("api/studio/class-bookings/555")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync("api/studio/class-bookings/555")).StatusCode);   // retry
        Assert.AreEqual(1, fake.ClassRemovals);
    }

    [TestMethod]
    public async Task BookingWhoseConnectionFailsIsNotBookedTwice()
    {
        var (app, fake, _) = NewApp();
        var client = As(app, await NewShopperTokenAsync(app));
        fake.FailBookingConnection = true;
        var failed = await client.PostAsJsonAsync("api/studio/class-bookings", FirstBooking);
        Assert.IsFalse(failed.IsSuccessStatusCode);
        Assert.AreEqual(0, fake.ClassBookings);
        fake.FailBookingConnection = false;
        var retry = await client.PostAsJsonAsync("api/studio/class-bookings", FirstBooking);
        Assert.IsTrue(retry.IsSuccessStatusCode);
        Assert.AreEqual(1, fake.ClassBookings);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsAndUseAFreshStaffTokenAfterExpiry()
    {
        var (app, fake, clock) = NewApp();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As(app, await NewShopperTokenAsync(app)).GetAsync("api/studio/admin/trainers")).StatusCode);

        var admin = As(app, ApiTokenHelper.GetAdminUserToken());
        var r = await admin.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "sam@example.test");
        await admin.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(1, fake.TokensIssued);   // cached while valid

        clock.Advance(TimeSpan.FromDays(3));      // the app has run for days: the token has expired
        Assert.AreEqual(HttpStatusCode.OK, (await admin.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(2, fake.TokensIssued);
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRangeWithOffsetsAcrossDst()
    {
        var (app, _, _) = NewApp();
        var client = As(app, await NewShopperTokenAsync(app));
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2027-03-13&to=2027-03-14");   // US clocks change on the 14th
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().Select(x => (x.GetProperty("startTime").GetString(), x.GetProperty("endTime").GetString())).ToList();
        CollectionAssert.AreEqual(new[]
        {
            ("2027-03-13T09:00:00-05:00", "2027-03-13T09:45:00-05:00"), ("2027-03-13T10:30:00-05:00", "2027-03-13T11:15:00-05:00"),
            ("2027-03-14T09:00:00-04:00", "2027-03-14T09:45:00-04:00"), ("2027-03-14T10:30:00-04:00", "2027-03-14T11:15:00-04:00"),
        }, slots);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2027-03-14&to=2027-03-13")).StatusCode);
    }
}
