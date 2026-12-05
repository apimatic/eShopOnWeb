using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Run against the Mindbody sandbox: the credentials come from user-secrets (Mindbody:*), nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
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

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var trainers = await ShopperClient().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, trainers.StatusCode);

        var booking = await ShopperClient().PostAsync("/api/studio/admin/class-bookings", Json("""{"shopper":"x","classId":1}"""));
        Assert.AreEqual(HttpStatusCode.Forbidden, booking.StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryTheirUtcOffsetAndDefaultToTodayPlusSevenDays()
    {
        var response = await ShopperClient().GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);

        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"T\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
            StringAssert.Matches(end, new System.Text.RegularExpressions.Regex(@"T\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }

        var first = DateOnly.FromDateTime(DateTimeOffset.Parse(classes.First().GetProperty("startTime").GetString()!).DateTime);
        var last = DateOnly.FromDateTime(DateTimeOffset.Parse(classes.Last().GetProperty("startTime").GetString()!).DateTime);
        Assert.IsTrue(last.DayNumber - first.DayNumber <= 7);
    }

    [TestMethod]
    public async Task ClassesCanBeListedForAnyRange()
    {
        var response = await ShopperClient().GetAsync("/api/studio/classes?from=2026-12-12&to=2026-12-12");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
            StringAssert.StartsWith(c.GetProperty("startTime").GetString(), "2026-12-12");

        var backwards = await ShopperClient().GetAsync("/api/studio/classes?from=2026-12-12&to=2026-12-10");
        Assert.AreEqual(HttpStatusCode.BadRequest, backwards.StatusCode);
    }

    [TestMethod]
    public async Task SessionTimesFollowTheStudiosOwnOffsetAcrossAClockChange()
    {
        var response = await ShopperClient().GetAsync("/api/studio/slots?sessionTypeId=23&from=2027-03-13&to=2027-03-14");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        var saturday = DateTimeOffset.Parse(slots.First().GetProperty("startTime").GetString()!);
        var sunday = DateTimeOffset.Parse(slots.First(s => s.GetProperty("startTime").GetString()!.StartsWith("2027-03-14")).GetProperty("startTime").GetString()!);
        Assert.AreNotEqual(saturday.Offset, sunday.Offset); // the studio moved its clocks that night
        Assert.AreEqual(saturday.TimeOfDay, sunday.TimeOfDay); // same wall-clock grid each day
        Assert.IsTrue(slots.All(s => DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)));
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsA4xxWithAReason()
    {
        var response = await ShopperClient().GetAsync("/api/studio/slots?sessionTypeId=987654&from=2026-12-07&to=2026-12-07");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task TrainersListAllContactDetailsForAdministrators()
    {
        var response = await AdminClient().GetAsync("/api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), name);
    }

    [TestMethod]
    public async Task AFirstBookingNeedsTheNewClientDetails()
    {
        var response = await ShopperClient().PostAsync("/api/studio/class-bookings", Json("""{"classId":1}"""));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "birthDate");
    }

    [TestMethod]
    public void StudioTimesAreAnchoredInTheStudiosZoneNotTheServers()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.Anchor(zone, new DateTime(2026, 12, 7, 7, 0, 0)).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.Anchor(zone, new DateTime(2026, 7, 7, 7, 0, 0)).Offset);
        // a value read from Mindbody keeps its wall clock whatever offset the parser gave it
        var parsed = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(5));
        Assert.AreEqual("2026-12-07T07:00:00-08:00", SiteClock.FromProvider(zone, parsed).ToString("yyyy-MM-dd'T'HH:mm:sszzz"));
    }
}
