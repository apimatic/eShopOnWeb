using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the Mindbody sandbox: the Mindbody settings come from configuration (user-secrets or
/// environment), never from this project.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    private static HttpClient ShopperClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient AdminClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    [TestMethod]
    public async Task ClassesNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryIsoTimesWithOffsetsAndAreAttendable()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();

        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(c.GetProperty("startTime").GetString() != c.GetProperty("endTime").GetString());
        }
        // Soonest first, and never a class that has already started.
        var starts = classes.Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!)).ToList();
        CollectionAssert.AreEqual(starts.OrderBy(s => s).ToList(), starts);
        Assert.IsTrue(starts.All(s => s > DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public async Task ClassesRejectABackwardsRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRangeWithOffsets()
    {
        var from = DateTime.UtcNow.Date.AddDays(10);
        var to = from.AddDays(2);
        var response = await ShopperClient().GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();

        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.AreEqual(3, days);
        foreach (var s in slots)
        {
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.AreEqual(TimeSpan.FromMinutes(60), end - start);
        }
    }

    [TestMethod]
    public async Task SlotsRefuseAClassSessionType()
    {
        // 9 is "Aerobics", a class type, not a one-to-one session.
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=9&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ShopperClient().GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersShowContactDetailsToAdministrators()
    {
        var response = await AdminClient().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();

        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String
                                        || t.GetProperty("email").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheStudioDetails()
    {
        var response = await ShopperClient().PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict);
    }

    [TestMethod]
    public async Task BookingACancellingItAndRepeatingEitherIsASuccess()
    {
        var shopper = ShopperClient();
        using var list = JsonDocument.Parse(await (await shopper.GetAsync("api/studio/classes?from=" +
            $"{DateTime.UtcNow.Date.AddDays(3):yyyy-MM-dd}&to={DateTime.UtcNow.Date.AddDays(6):yyyy-MM-dd}")).Content.ReadAsStringAsync());
        var classId = list.RootElement.GetProperty("classes").EnumerateArray().First().GetProperty("id").GetInt32();

        var details = new
        {
            classId,
            homeLocationId = 1,
            streetAddress = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-23",
            mobilePhone = "805-555-0142",
            referredBy = "Google"
        };

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", details);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var bookingId = firstBody.RootElement.GetProperty("bookingId").GetInt64();

        // The app sends it again after a timeout: still a success, the same booking.
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        using var againBody = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, againBody.RootElement.GetProperty("bookingId").GetInt64());

        // Someone else's booking looks like no booking.
        Assert.AreEqual(HttpStatusCode.NotFound, (await AdminClient().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }
}
