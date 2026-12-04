using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests against the real Mindbody sandbox (no stubs). They need the MINDBODY_* environment variables and are
/// reported inconclusive without them.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        if (!ProgramTest.HasSandbox) Assert.Inconclusive("MINDBODY_* sandbox environment variables are not set.");
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static readonly object ClientDetails = new
    {
        firstName = "Test",
        lastName = "Shopper",
        homeLocationId = 1,
        addressLine1 = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055550100",
        referredBy = "Google",
    };

    [TestMethod]
    public async Task EndpointsRequireSignIn()
    {
        var anonymous = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var book = await shopper.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "demouser-896816@microsoft.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, book.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7Days_WithOffsets()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassesRangeIsHonoured_AndBackwardsRangeIsRefused()
    {
        var shopper = Shopper();
        var tomorrow = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        var ok = await Json(await shopper.GetAsync($"/api/studio/classes?from={tomorrow}&to={tomorrow}"));
        foreach (var c in ok.GetProperty("classes").EnumerateArray())
            StringAssert.StartsWith(c.GetProperty("startTime").GetString(), tomorrow);
        var bad = await shopper.GetAsync("/api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRange_WithTheStudioOffsetAcrossDaylightSaving()
    {
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=23&from=2026-03-07&to=2026-03-09");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots");
        var offsets = new HashSet<string>();
        var days = new HashSet<string>();
        foreach (var s in slots.EnumerateArray())
        {
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(30), end - start);
            offsets.Add(start.Offset.ToString());
            days.Add(start.ToString("yyyy-MM-dd"));
        }
        CollectionAssert.AreEquivalent(new[] { "2026-03-07", "2026-03-08", "2026-03-09" }, new List<string>(days));
        Assert.AreEqual(2, offsets.Count, "the studio offset changes with daylight saving on 2026-03-08");
    }

    [TestMethod]
    public async Task SlotsRefuseUnknownSessionTypeAndBadRange()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("/api/studio/slots?sessionTypeId=999999&from=2026-12-01&to=2026-12-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/studio/slots?sessionTypeId=23&from=2026-12-05&to=2026-12-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/studio/slots?from=2026-12-01&to=2026-12-02")).StatusCode);
        // a class session type is not a one-to-one session type
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/studio/slots?sessionTypeId=9&from=2026-12-01&to=2026-12-02")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersShowAllContactFieldsToAdministrators()
    {
        var response = await Admin().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), $"trainer lacks '{name}'");
    }

    [TestMethod]
    public async Task UnknownBookingsCannotBeCancelled()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("/api/studio/class-bookings/doesnotexist")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("/api/studio/appointment-bookings/doesnotexist")).StatusCode);
    }

    [TestMethod]
    public async Task ARetriedClassBookingIsOneBooking_AndOnlyTheOwnerCanCancel()
    {
        var shopper = Shopper();
        var classes = await Json(await shopper.GetAsync("/api/studio/classes?from=2026-12-09&to=2026-12-12"));
        var first = classes.GetProperty("classes")[0];
        var classId = first.GetProperty("id").GetInt32();
        var request = new { classId, client = ClientDetails };

        // the same request sent several times at once, as a retrying app would
        var calls = new List<Task<HttpResponseMessage>>();
        for (var i = 0; i < 3; i++) calls.Add(shopper.PostAsJsonAsync("/api/studio/class-bookings", request));
        var ids = new HashSet<string>();
        foreach (var call in calls)
        {
            var r = await call;
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            var booking = (await Json(r)).GetProperty("booking");
            Assert.AreEqual(first.GetProperty("startTime").GetString(), booking.GetProperty("startTime").GetString());
            ids.Add(booking.GetProperty("bookingId").GetString()!);
        }
        Assert.AreEqual(1, ids.Count, "retries must return the one booking");
        var bookingId = new List<string>(ids)[0];

        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AnAdministratorCanBookAShopperIntoAClass()
    {
        var admin = Admin();
        var classes = await Json(await admin.GetAsync("/api/studio/classes?from=2026-12-14&to=2026-12-17"));
        var classId = classes.GetProperty("classes")[0].GetProperty("id").GetInt32();
        var response = await admin.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "admin-896816@microsoft.com", classId, client = ClientDetails });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = (await Json(response)).GetProperty("booking").GetProperty("bookingId").GetString();
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "nobody@example.com", classId })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await admin.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}

[TestClass]
public class StudioSettingsTest
{
    [TestMethod]
    public void EverySettingIsRequiredAndBaseUrlIsOptional()
    {
        Assert.AreEqual(4, MindbodySettings.Validate(new MindbodySettings()).Count);
        Assert.AreEqual(4, MindbodySettings.Validate(new MindbodySettings { ApiKey = " ", SiteId = "", Username = null, Password = "\t" }).Count);
        var ok = new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" };
        Assert.AreEqual(0, MindbodySettings.Validate(ok).Count);
        Assert.AreEqual(1, MindbodySettings.Validate(new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "not a url" }).Count);
        Assert.AreEqual(0, MindbodySettings.Validate(new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "https://example.test/base" }).Count);
    }

    [TestMethod]
    public void TheHostRefusesToStartWithAMissingSetting()
    {
        using var factory = ProgramTest.Create(new Dictionary<string, string?> { ["Mindbody:ApiKey"] = "k", ["Mindbody:SiteId"] = "1", ["Mindbody:Username"] = "u", ["Mindbody:Password"] = "  " });
        Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
    }

    [TestMethod]
    public void StudioTimesUseTheStudioOffsetForTheDay()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual(TimeSpan.FromHours(-8), StudioSiteContext.AtSite(new DateTime(2026, 3, 7, 12, 0, 0), zone).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), StudioSiteContext.AtSite(new DateTime(2026, 3, 8, 12, 0, 0), zone).Offset);
        // the offset the SDK attached to an offset-less wall-clock text is ignored
        var raw = new DateTimeOffset(2026, 12, 4, 9, 15, 0, TimeSpan.FromHours(5));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 4, 9, 15, 0, TimeSpan.FromHours(-8)), StudioSiteContext.AtSite(raw, zone));
    }
}
