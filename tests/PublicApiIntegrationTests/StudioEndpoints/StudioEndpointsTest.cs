using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox through the app (nothing is stubbed). The sandbox settings come from the
/// "Mindbody:" configuration section (user-secrets), see the repository README for how to load them.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2}|Z)$");

    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => As(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => As(ApiTokenHelper.GetAdminUserToken());

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static object ClassBody(int classId) => new
    {
        classId,
        homeLocationId = 1,
        streetAddress = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055551234",
        referredBy = "Google",
    };

    [TestMethod]
    public async Task StudioEndpointsNeedASignedInCaller()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "x", classId = 1 }))).StatusCode);
    }

    [TestMethod]
    public async Task ClassesCoverTodayAndTheNextSevenDaysWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadJson(response);
        var from = DateOnly.ParseExact(body.GetProperty("from").GetString()!, "yyyy-MM-dd");
        var to = DateOnly.ParseExact(body.GetProperty("to").GetString()!, "yyyy-MM-dd");
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
            Assert.IsFalse(c.TryGetProperty("trainerEmail", out _));
        }
    }

    [TestMethod]
    public async Task ClassesRejectABackwardsRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue((await ReadJson(response)).GetProperty("message").GetString()!.Length > 0);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOfEveryDayWithOffsets()
    {
        var from = DateTime.UtcNow.Date.AddDays(2);
        var to = from.AddDays(1);
        var response = await Shopper().GetAsync($"api/studio/slots?sessionTypeId=23&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await ReadJson(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!)
                                     && IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!)));
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.AreEqual(2, days);
    }

    [TestMethod]
    public async Task SlotsRefuseAClassSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=4&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeTrainersWithContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadJson(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsFalse(body.GetProperty("contactDetailsMissing").GetBoolean());
        Assert.IsTrue(trainers.Any(t => t.TryGetProperty("mobilePhone", out var p) && p.ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task ABookedClassCanBeRepeatedAndCancelledAndCancelledAgain()
    {
        var shopper = Shopper();
        var from = DateTime.UtcNow.Date.AddDays(3);
        var list = await ReadJson(await shopper.GetAsync($"api/studio/classes?from={from:yyyy-MM-dd}&to={from:yyyy-MM-dd}"));
        var classId = list.GetProperty("classes").EnumerateArray().First().GetProperty("id").GetInt32();

        var first = await shopper.PostAsync("api/studio/class-bookings", Json(ClassBody(classId)));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await ReadJson(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        // The app resends when it gets no answer: the repeat is the same booking, not a refusal.
        var again = await shopper.PostAsync("api/studio/class-bookings", Json(new { classId }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await ReadJson(again)).GetProperty("bookingId").GetInt64());

        // Someone else's cancel is not found.
        var other = await Admin().DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);
    }

    [TestMethod]
    public async Task AnAppointmentCanBeBookedRepeatedAndCancelled()
    {
        var shopper = Shopper();
        // A weekday ten days out at 10:00 studio time; the sandbox staff are free then.
        var day = DateTime.UtcNow.Date.AddDays(10);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(1);
        var slots = await ReadJson(await shopper.GetAsync($"api/studio/slots?sessionTypeId=23&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}"));
        var start = slots.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!)
            .First(s => s.Substring(11, 5) == "10:00");

        var first = await shopper.PostAsync("api/studio/appointment-bookings", Json(new
        {
            sessionTypeId = 23,
            startTime = start,
            homeLocationId = 1,
            streetAddress = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-05-17",
            mobilePhone = "8055551234",
            referredBy = "Google",
        }));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await ReadJson(first);
        var id = booking.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(DateTimeOffset.Parse(start), DateTimeOffset.Parse(booking.GetProperty("startTime").GetString()!));

        var again = await shopper.PostAsync("api/studio/appointment-bookings", Json(new { sessionTypeId = 23, startTime = start }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(id, (await ReadJson(again)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task ABookingTheStudioCannotCarryOutIsA4xxWithAReason()
    {
        var response = await Shopper().PostAsync("api/studio/class-bookings", Json(new { classId = 1 }));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
        Assert.IsTrue((await ReadJson(response)).GetProperty("reason").GetString()!.Length > 0);
    }
}
