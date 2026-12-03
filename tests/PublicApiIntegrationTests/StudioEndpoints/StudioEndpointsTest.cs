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

/// <summary>These tests call the real Mindbody sandbox (no stubs); the settings come from user-secrets or the MINDBODY_* variables.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$");

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task EveryStudioEndpointNeedsASignedInUser()
    {
        var anonymous = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Json(response)).EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, IsoWithOffset);
            StringAssert.Matches(end, IsoWithOffset);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.UtcNow.AddHours(-1), "classes that are over are not listed");
            Assert.IsTrue(DateTimeOffset.Parse(start) < DateTimeOffset.UtcNow.AddDays(9));
            Assert.IsFalse(c.TryGetProperty("clients", out _), "other shoppers' details never leave the app");
        }
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue((await Json(response)).TryGetProperty("reason", out _));
    }

    [TestMethod]
    public async Task SlotsCoverEveryDayOfAWideRange()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2027-01-01&to=2027-03-31");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).EnumerateArray().ToList();
        var starts = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)).ToList();
        Assert.AreEqual(90, starts.Select(s => s.Date).Distinct().Count(), "Jan 1 to Mar 31 2027 is 90 days");
        foreach (var s in slots)
        {
            StringAssert.Matches(s.GetProperty("startTime").GetString()!, IsoWithOffset);
            Assert.AreEqual(TimeSpan.FromMinutes(60),
                DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!));
        }
        // the studio's clocks change in March 2027: the offset follows
        Assert.IsTrue(starts.Select(s => s.Offset).Distinct().Count() >= 2);
    }

    [TestMethod]
    public async Task SlotsNeedAnAppointmentSessionTypeAndARange()
    {
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=200")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForTheFrontDeskOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        foreach (var name in new[] { "email", "mobilePhone", "homePhone", "workPhone", "address", "city", "state", "postalCode" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), name);
    }

    [TestMethod]
    public async Task AdminBookingIsForTheFrontDeskOnlyAndNeedsAKnownShopper()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 })).StatusCode);
        var response = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@nowhere.example", classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingASessionInThePastIsRefusedWithAReason()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/appointment-bookings",
            new { sessionTypeId = 200, startTime = "2020-01-06T10:00:00-08:00" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("start_in_the_past", (await Json(response)).GetProperty("reason").GetString());
    }

    [TestMethod]
    public async Task ABookingCanBeRepeatedAndCancelledOnlyByItsOwner()
    {
        var shopper = Shopper();
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd");
        var listed = (await Json(await shopper.GetAsync($"api/studio/classes?from={from}&to={to}"))).EnumerateArray().ToList();
        var candidate = listed.First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2);
        var body = new
        {
            classId = candidate.GetProperty("id").GetInt32(),
            homeLocationId = 1, addressLine1 = "870 Broad St", city = "San Luis Obispo", state = "CA", postalCode = "93401",
            birthDate = "1990-05-17", mobilePhone = "8055551234", referredBy = "Google",
        };

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.IsTrue(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var id = booking.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(candidate.GetProperty("startTime").GetString(), booking.GetProperty("startTime").GetString());

        // the app sends it again when it got no answer: same booking, still a success
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.IsTrue(again.IsSuccessStatusCode);
        Assert.AreEqual(id, (await Json(again)).GetProperty("bookingId").GetInt64());

        // somebody else's booking is not theirs to cancel
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }
}
