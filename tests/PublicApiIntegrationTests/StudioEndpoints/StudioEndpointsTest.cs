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
/// Runs against the Mindbody sandbox (the credentials come from the Mindbody: configuration section, loaded
/// from user-secrets). Mindbody is not stubbed. Every booking a test makes it cancels again.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.Compiled);

    private static readonly object FirstBookingDetails = new
    {
        homeLocationId = 1,
        addressLine1 = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-05-17",
        mobilePhone = "8055551234",
        referredBy = "Google",
    };

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task ClassesNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has classes in the next week");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
        var first = DateTimeOffset.Parse(body.GetProperty("from").GetString()!);
        var last = DateTimeOffset.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, (last - first).Days);
    }

    [TestMethod]
    public async Task ClassesRespectTheRangeGiven()
    {
        var day = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        var response = await Shopper().GetAsync($"api/studio/classes?from={day}&to={day}");
        response.EnsureSuccessStatusCode();
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        foreach (var c in classes)
            Assert.AreEqual(day, c.GetProperty("startTime").GetString()![..10]);
    }

    [TestMethod]
    public async Task ClassesRefuseAnInvertedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOnEveryDayWithOffsetTimes()
    {
        var from = DateTime.UtcNow.Date.AddDays(5);
        var to = from.AddDays(2);
        var response = await Shopper().GetAsync(
            $"api/studio/slots?sessionTypeId=23&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(3, days.Count);
        foreach (var s in slots)
        {
            var start = s.GetProperty("startTime").GetString()!;
            var end = s.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.AreEqual(30, (DateTimeOffset.Parse(end) - DateTimeOffset.Parse(start)).TotalMinutes);
        }
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task AdminBookingForAShopperIsForAdministratorsOnly()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingARepeatedAndCancelledClassAnswersSuccessEveryTime()
    {
        var shopper = Shopper();
        var day = DateTime.UtcNow.Date.AddDays(4).ToString("yyyy-MM-dd");
        var list = await Json(await shopper.GetAsync($"api/studio/classes?from={day}&to={day}"));
        var classId = list.GetProperty("classes").EnumerateArray().Last().GetProperty("id").GetInt32();

        var body = new System.Collections.Generic.Dictionary<string, object?> { ["classId"] = classId };
        foreach (var p in FirstBookingDetails.GetType().GetProperties())
            body[p.Name] = p.GetValue(FirstBookingDetails);

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.IsTrue(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await Json(first)).GetProperty("bookingId").GetInt64();

        // The mobile app sends it again when it gets no answer: still a success, the same booking.
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.IsTrue(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // Someone else's booking is not theirs to cancel.
        var other = await Admin().DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.IsTrue(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.IsTrue(cancelAgain.IsSuccessStatusCode, await cancelAgain.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task ABookingFromAnewShopperNeedsTheClientDetails()
    {
        var response = await Admin().PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        // either the studio account exists already (then the class is refused) or the details are asked for
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict,
            response.StatusCode.ToString());
        Assert.IsTrue((await response.Content.ReadAsStringAsync()).Length > 0);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsRefusedWithAReason()
    {
        var response = await Shopper().DeleteAsync("api/studio/appointment-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsTrue((await Json(response)).GetProperty("Message").GetString()!.Length > 0);
    }
}
