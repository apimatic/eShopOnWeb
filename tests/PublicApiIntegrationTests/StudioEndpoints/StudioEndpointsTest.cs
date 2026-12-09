using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox through the app: the Mindbody:* settings must be available
/// (user-secrets or environment), otherwise the host refuses to start.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "someone", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        var from = DateOnly.Parse(root.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(root.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        foreach (var c in root.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                // ISO-8601 date-time with its UTC offset
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _), text);
                Assert.IsTrue(text.EndsWith("Z") || text.Length > 6 && (text[^6] == '+' || text[^6] == '-'), text);
            }
        }
    }

    [TestMethod]
    public async Task ClassesRefuseAnInvertedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRangeWithOffsets()
    {
        // 200 is a one-to-one session type the sandbox offers online and gives start times for.
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-07&to=2030-01-09");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().Count();
        Assert.AreEqual(3, days);
        foreach (var s in slots)
        {
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.IsTrue(end > start);
            Assert.AreEqual(start.Offset, end.Offset); // no DST change inside a January session
        }
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionTypeAndAMissingRange()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-07&to=2030-01-09")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?sessionTypeId=200")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersCarryContactDetailsForTheFrontDesk()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), name);
    }

    [TestMethod]
    public async Task ABookingNeedsTheNewClientDetailsOnTheFirstBookingAndAKnownClass()
    {
        var shopper = Shopper();
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);

        response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings",
            new { sessionTypeId = 200, startTime = DateTimeOffset.UtcNow.AddDays(3) });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, response.StatusCode.ToString());
    }

    [TestMethod]
    public async Task CancelRefusesABookingTheCallerNeverMade()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task ABookedClassCanBeRepeatedAndCancelled()
    {
        var shopper = Shopper();
        var list = await shopper.GetFromJsonAsync<JsonElement>("api/studio/classes");
        var target = list.GetProperty("classes").EnumerateArray()
            .First(c => !c.GetProperty("isFull").GetBoolean() && c.GetProperty("spotsLeft").GetInt32() > 2);
        var classId = target.GetProperty("id").GetInt32();

        var request = new
        {
            classId,
            homeLocationId = 1,
            addressLine1 = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            birthDate = "1990-05-01",
            mobilePhone = "8055551234",
            referredBy = "Google",
        };

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await first.Content.ReadFromJsonAsync<JsonElement>();
        var bookingId = booking.GetProperty("bookingId").GetInt64();

        // The app sends the request again: same booking, still a success.
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetInt64());

        // Someone else cannot cancel it.
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancel.StatusCode);
        // Cancelling again (a retry) is still a success.
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
