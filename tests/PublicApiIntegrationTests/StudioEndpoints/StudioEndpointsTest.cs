using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests talk to the real Mindbody sandbox (the credentials come from user-secrets); nothing is stubbed.
/// Only the connection-failure test puts a handler under the SDK's HttpClient, and that handler still forwards
/// every request to the real sandbox before it drops the answer.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient As(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => As(ProgramTest.NewClient, ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Shopper(string? name = null) =>
        As(ProgramTest.NewClient, name is null ? ApiTokenHelper.GetNormalUserToken() : ApiTokenHelper.GetTokenFor(name));

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireSignIn()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        var post = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysWithOffsetTimes()
    {
        var r = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var body = await Json(r);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            foreach (var f in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(f).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith("Z") || text.Contains('+') || text.LastIndexOf('-') > 10),
                    $"{f} '{text}' must carry a UTC offset");
            }
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow.AddMinutes(-1));
            Assert.IsFalse(c.TryGetProperty("clients", out _));
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedOrHugeRange()
    {
        var shopper = Shopper();
        var r = await shopper.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(r)).GetProperty("reason").GetString()));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=2030-01-01&to=2030-06-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartOnEveryDayWithOffsets()
    {
        var from = DateTime.UtcNow.Date.AddDays(10);
        var r = await Shopper().GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var slots = (await Json(r)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 2);
        var starts = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)).ToList();
        Assert.AreEqual(2, starts.Select(s => s.Date).Distinct().Count());
        Assert.AreEqual(TimeSpan.FromMinutes(60),
            DateTimeOffset.Parse(slots[0].GetProperty("endTime").GetString()!) - starts[0]);
    }

    [TestMethod]
    public async Task SlotsRejectASessionTypeThatIsNotAOneToOneSession()
    {
        var r = await Shopper().GetAsync("api/studio/slots?sessionTypeId=4&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task AdminSeesEveryTrainerWithContactDetails()
    {
        var r = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var trainers = (await Json(r)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("active").GetBoolean() == false), "inactive trainers are included");
        Assert.IsTrue(trainers.Any(t => t.GetProperty("homePhone").ValueKind == JsonValueKind.String), "contact details are included");
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = Shopper($"esw-nodetails-{Guid.NewGuid():N}@example.com");
        var cls = await FirstClassId();
        var r = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        var reason = (await Json(r)).GetProperty("reason").GetString()!;
        foreach (var f in new[] { "homeLocationId", "addressLine1", "city", "state", "postalCode", "birthDate", "mobilePhone", "referral" })
            StringAssert.Contains(reason, f);
    }

    [TestMethod]
    public async Task UnknownClassAndUnknownBookingAreRefusedWithAReason()
    {
        var shopper = Shopper();
        var r = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(r)).GetProperty("reason").GetString()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }

    private static object NewClientDetails(string tag) => new
    {
        homeLocationId = 1,
        firstName = "Esw",
        lastName = "Test" + tag[..8],
        addressLine1 = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-05-17",
        mobilePhone = "8055551234",
        referral = "Google",
    };

    private static async Task<int> FirstClassId(int skip = 0)
    {
        var r = await Shopper().GetAsync("api/studio/classes?from=" + DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") +
                                         "&to=" + DateTime.UtcNow.AddDays(4).ToString("yyyy-MM-dd"));
        return (await Json(r)).GetProperty("classes").EnumerateArray().Skip(skip).First().GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task ClassBookingLifecycle_TwiceAtOnceIsOneBooking_AndOnlyTheOwnerCanCancel()
    {
        var tag = Guid.NewGuid().ToString("N");
        var name = $"esw-{tag}@example.com";
        var shopper = Shopper(name);
        var cls = await FirstClassId();
        var body = new { classId = cls, client = NewClientDetails(tag) };

        var both = await Task.WhenAll(shopper.PostAsJsonAsync("api/studio/class-bookings", body),
                                      shopper.PostAsJsonAsync("api/studio/class-bookings", body));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var a = await Json(both[0]);
        var b = await Json(both[1]);
        Assert.AreEqual(a.GetProperty("bookingId").GetInt64(), b.GetProperty("bookingId").GetInt64());
        Assert.AreEqual("booked", a.GetProperty("status").GetString());
        var id = a.GetProperty("bookingId").GetInt64();

        // a retry after success is the same success
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls });
        Assert.AreEqual(id, (await Json(again)).GetProperty("bookingId").GetInt64());

        // someone else cannot cancel it, and cannot tell that it exists
        var other = Shopper($"esw-other-{tag}@example.com");
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);

        var cancels = await Task.WhenAll(shopper.DeleteAsync($"api/studio/class-bookings/{id}"), shopper.DeleteAsync($"api/studio/class-bookings/{id}"));
        foreach (var c in cancels) Assert.AreEqual(HttpStatusCode.OK, c.StatusCode, await c.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }

    /// <summary>Forwards to the real sandbox, then drops the answer to the matching call.</summary>
    private sealed class DropAnswerHandler : DelegatingHandler
    {
        private readonly string _pathPart;
        public int Dropped;

        public DropAnswerHandler(string pathPart) : base(new SocketsHttpHandler()) => _pathPart = pathPart;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath.Contains(_pathPart, StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref Dropped) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task LostAnswerToABookingIsSettledByLookingItUp()
    {
        var handler = new DropAnswerHandler("addclienttoclass");
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler)));
        var tag = Guid.NewGuid().ToString("N");
        var shopper = As(app.CreateClient(), ApiTokenHelper.GetTokenFor($"esw-lost-{tag}@example.com"));
        var cls = await FirstClassId(2);

        var r = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls, client = NewClientDetails(tag) });
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual(1, handler.Dropped);
        var id = (await Json(r)).GetProperty("bookingId").GetInt64();
        Assert.IsTrue(id > 0);

        // exactly one visit exists: a second request is the same booking, not a second one
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls });
        Assert.AreEqual(id, (await Json(again)).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }
}
