using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the real Mindbody sandbox (settings from the MINDBODY_* environment variables of the run).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex Offset = new(@"[+-]\d{2}:\d{2}$");

    private static readonly object NewClientBody = new
    {
        firstName = "Demo",
        lastName = "Shopper",
        homeLocationId = 1,
        addressLine1 = "1 Main St",
        city = "Waterloo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-05-17",
        mobilePhone = "8055550100",
        referredBy = "Google"
    };

    private static HttpClient Shopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient Admin()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task ClassesNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryIsoTimesWithAnOffsetAndDefaultToEightDays()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(Offset.IsMatch(start), start);
            Assert.IsTrue(Offset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.UtcNow, "an ended class is not one a shopper can attend");
        }
        var days = classes.Select(c => c.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.IsTrue(days <= 8);
    }

    [TestMethod]
    public async Task ClassesRefuseAReversedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2026-12-12&to=2026-12-10");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRange()
    {
        var from = DateTime.UtcNow.AddDays(3).Date;
        var to = from.AddDays(1);
        var response = await Shopper().GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEquivalent(new[] { $"{from:yyyy-MM-dd}", $"{to:yyyy-MM-dd}" }, days);
        foreach (var s in slots)
        {
            Assert.IsTrue(Offset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.AreEqual(TimeSpan.FromMinutes(60), DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2026-12-20&to=2026-12-21");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String || t.GetProperty("address").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = Shopper();
        var classes = await Json(await shopper.GetAsync("api/studio/classes"));
        var id = classes.GetProperty("classes").EnumerateArray().First(c => c.GetProperty("spotsLeft").GetInt32() > 0).GetProperty("classId").GetInt32();

        var fresh = ProgramTest.NewClient;
        // a name no studio client was ever created for
        fresh.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            ApiTokenHelper.GetUserToken($"newbie-{Guid.NewGuid():N}@example.com"));
        var response = await fresh.PostAsJsonAsync("api/studio/class-bookings", new { classId = id });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        foreach (var field in new[] { "addressLine1", "city", "state", "postalCode", "birthDate", "mobilePhone", "referredBy", "homeLocationId" })
            StringAssert.Contains(text, field);
    }

    [TestMethod]
    public async Task BookingAnUnknownClassIsRefused()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/class-bookings", new { classId = 99999999, client = NewClientBody });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ABookingCanBeRepeatedAndCancelledByItsOwnerOnly()
    {
        var shopper = Shopper();
        var classes = await Json(await shopper.GetAsync("api/studio/classes"));
        var id = classes.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("spotsLeft").GetInt32() > 2)
            .Select(c => c.GetProperty("classId").GetInt32()).Last();

        var body = new { classId = id, client = NewClientBody };
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetString()!;
        Assert.IsTrue(Offset.IsMatch(booking.GetProperty("startTime").GetString()!));

        try
        {
            // the app resends when it got no answer: the same booking comes back, not a second one
            var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
            Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetString());

            // another signed-in person cannot cancel it
            var other = Admin();
            Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        }
        finally
        {
            var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        }

        // and a resent cancellation is still a success
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminBooksAShopperIntoAClassAndTheShopperCancelsIt()
    {
        var shopper = Shopper();
        var classes = await Json(await shopper.GetAsync("api/studio/classes"));
        var id = classes.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("spotsLeft").GetInt32() > 2)
            .Select(c => c.GetProperty("classId").GetInt32()).First();

        var admin = Admin();
        var response = await admin.PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopper = "demouser-3a8d32@microsoft.com", classId = id, client = NewClientBody });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = (await Json(response)).GetProperty("bookingId").GetString()!;

        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = id })).StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
    }

    /// <summary>Lets reads through to the sandbox; a class booking write loses its connection after it was sent.</summary>
    private sealed class DroppedWriteHandler : DelegatingHandler
    {
        public DroppedWriteHandler() : base(new SocketsHttpHandler()) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("addclienttoclass", StringComparison.OrdinalIgnoreCase)
                ? throw new HttpRequestException("connection reset")
                : base.SendAsync(request, ct);
    }

    [TestMethod]
    public async Task ABookingWhoseConnectionDropsIsNotReportedAsABareFailure()
    {
        using var factory = ProgramTest.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddHttpClient("MindbodyPublicApiClient").ConfigurePrimaryHttpMessageHandler(() => new DroppedWriteHandler())));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var classes = await Json(await client.GetAsync("api/studio/classes"));
        var id = classes.GetProperty("classes").EnumerateArray().Where(c => c.GetProperty("spotsLeft").GetInt32() > 2)
            .Select(c => c.GetProperty("classId").GetInt32()).First();

        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = id, client = NewClientBody });

        // the studio never saw the write, the settling re-read finds no visit: the claim stays "unknown" and the
        // answer asks for the same request to be repeated; it never leaks SDK text
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("MindbodyPublicApi", StringComparison.OrdinalIgnoreCase), text);
        StringAssert.Contains(text, "repeat the request");
    }
}
