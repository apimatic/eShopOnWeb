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
/// Runs against the real Mindbody sandbox (credentials come from the Mindbody: configuration section, i.e. user-secrets).
/// Nothing of Mindbody is stubbed.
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

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysWithOffsets()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassesRejectReversedRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await ReadAsync(response)).GetProperty("reason").GetString()));
    }

    [TestMethod]
    public async Task SlotsCoverEachDayOfTheRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=264&from=2030-03-01&to=2030-03-03");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().ToList();
        Assert.AreEqual(3, days.Count);
        foreach (var s in slots)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsRejectUnknownSessionType()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-03-01&to=2030-03-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ShopperClient().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await AdminClient().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(body.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetailsAndRepeatsAreSafe()
    {
        var shopper = ShopperClient();
        var classes = await ReadAsync(await shopper.GetAsync("api/studio/classes"));
        var candidate = classes.GetProperty("classes").EnumerateArray().FirstOrDefault(c => c.GetProperty("spotsLeft").GetInt32() > 1);
        if (candidate.ValueKind == JsonValueKind.Undefined)
            Assert.Inconclusive("The sandbox has no bookable class in the next week.");
        var classId = candidate.GetProperty("id").GetInt32();

        var details = new
        {
            classId,
            profile = new
            {
                homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo", state = "CA", postalCode = "93401",
                birthDate = "1990-05-01", mobilePhone = "8055550123", referredBy = "Google",
            },
        };

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", details);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booked = await ReadAsync(first);
        var bookingId = booked.GetProperty("bookingId").GetString()!;
        Assert.IsTrue(IsoWithOffset.IsMatch(booked.GetProperty("startTime").GetString()!));

        // The app sends the request again when it gets no answer: the repeat must be a success with the same booking.
        var repeat = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(bookingId, (await ReadAsync(repeat)).GetProperty("bookingId").GetString());

        // Somebody else's booking is not theirs to cancel.
        Assert.AreEqual(HttpStatusCode.NotFound, (await AdminClient().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingNeedsAnAdministratorAndAKnownShopper()
    {
        var body = new { shopper = "demouser-e07c6f@microsoft.com", classId = 1 };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ShopperClient().PostAsJsonAsync("api/studio/admin/class-bookings", body)).StatusCode);

        var unknown = await AdminClient().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@nowhere.test", classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }
}
