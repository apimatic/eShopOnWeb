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
/// These tests call the real Mindbody sandbox through the app (nothing is stubbed). The sandbox
/// credentials come from the MINDBODY_* environment variables.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const int AppointmentSessionTypeId = 264;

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
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        var classes = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();

        Assert.IsTrue(classes.Count > 0);
        var first = classes[0].GetProperty("startTime").GetDateTimeOffset();
        var last = classes[^1].GetProperty("startTime").GetDateTimeOffset();
        Assert.IsTrue((last.Date - first.Date).TotalDays <= 7);
        var iso = new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2}|Z)$");
        foreach (var c in classes)
        {
            // ISO-8601 with an explicit offset, and an end after the start.
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, iso);
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, iso);
            Assert.IsTrue(c.GetProperty("endTime").GetDateTimeOffset() > c.GetProperty("startTime").GetDateTimeOffset());
        }
    }

    [TestMethod]
    public async Task ClassesForASingleDayAreOnThatDay()
    {
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await ShopperClient().GetAsync($"api/studio/classes?from={day}&to={day}");
        response.EnsureSuccessStatusCode();
        foreach (var c in (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray())
            StringAssert.StartsWith(c.GetProperty("startTime").GetString()!, day);
    }

    [TestMethod]
    public async Task ClassesRefuseAReversedRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInAnyRange()
    {
        var response = await ShopperClient().GetAsync($"api/studio/slots?sessionTypeId={AppointmentSessionTypeId}&from=2026-03-07&to=2026-03-09");
        response.EnsureSuccessStatusCode();
        var slots = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();

        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { "2026-03-07", "2026-03-08", "2026-03-09" }, days);
        // The clocks go forward on 2026-03-08: the same wall time carries a different offset.
        Assert.IsTrue(slots.First(s => s.GetProperty("startTime").GetString()!.StartsWith("2026-03-07T06:00")).GetProperty("startTime").GetString()!.EndsWith("-08:00"));
        Assert.IsTrue(slots.First(s => s.GetProperty("startTime").GetString()!.StartsWith("2026-03-08T06:00")).GetProperty("startTime").GetString()!.EndsWith("-07:00"));
        foreach (var s in slots)
            Assert.IsTrue(s.GetProperty("endTime").GetDateTimeOffset() > s.GetProperty("startTime").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task SlotsNeedTheirParameters()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?from=2026-03-07&to=2026-03-09");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ShopperClient().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await AdminClient().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        var trainers = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task AFirstBookingNeedsTheNewClientDetails()
    {
        var classes = await (await ShopperClient().GetAsync("api/studio/classes")).Content.ReadFromJsonAsync<JsonElement>();
        var classId = classes[0].GetProperty("id").GetInt32();

        var response = await ShopperClient().PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingAClassTwiceGivesTheSameSuccessAndCancellingWorks()
    {
        var shopper = ShopperClient();
        var classes = await (await shopper.GetAsync("api/studio/classes")).Content.ReadFromJsonAsync<JsonElement>();
        var classId = classes.EnumerateArray().Last().GetProperty("id").GetInt32();
        var body = new
        {
            classId,
            homeLocationId = 1,
            streetAddress = "12 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-05-17",
            mobilePhone = "8055550123",
            referralSource = "Google",
        };

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        var firstText = await first.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, firstText);

        // The app resends when it gets no answer in time: the same request must get the same success.
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(firstText, await again.Content.ReadAsStringAsync());

        var bookingId = JsonDocument.Parse(firstText).RootElement.GetProperty("bookingId").GetInt64();

        // Someone else cannot cancel it.
        var other = await AdminClient().DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancelled = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);
        var cancelledAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelledAgain.StatusCode);
    }
}
