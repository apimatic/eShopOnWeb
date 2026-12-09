using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox (credentials from user-secrets / the Mindbody: configuration section).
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

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static readonly System.Text.RegularExpressions.Regex IsoWithOffset =
        new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d[+-]\d\d:\d\d$");

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAndFrontDeskBookingAreForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);

        var admin = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, admin.StatusCode);
    }

    [TestMethod]
    public async Task ClassesListCoversTodayAndSevenDaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.ParseExact(doc.RootElement.GetProperty("from").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateOnly.ParseExact(doc.RootElement.GetProperty("to").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has classes in the next week");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "only classes that can still be attended");
        }
    }

    [TestMethod]
    public async Task ClassesRejectBackwardsRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "must not be before");
    }

    [TestMethod]
    public async Task SlotsCarryTheSitesOffsetAcrossADaylightSavingChange()
    {
        // 60 Min 1on1 in the sandbox. Across the March change the offset moves from -08:00 to -07:00.
        var year = DateTime.UtcNow.Year + 1;
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync($"api/studio/slots?sessionTypeId=200&from={year}-03-01&to={year}-03-31");
        if (response.StatusCode == HttpStatusCode.NotFound) Assert.Inconclusive("the sandbox has no session type 200");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var starts = doc.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(starts.Count > 0);
        Assert.IsTrue(starts.All(s => IsoWithOffset.IsMatch(s)));
        Assert.IsTrue(starts.Any(s => s.EndsWith("-08:00")) && starts.Any(s => s.EndsWith("-07:00")), "both offsets appear");
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingAnUnknownClassIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/class-bookings", Json("{\"classId\":999999999}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersListsEveryTrainerWithContactFields()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(trainers.GetArrayLength() > 100, "all pages are read, not just the first 100");
        var first = trainers[0];
        foreach (var field in new[] { "email", "mobilePhone", "homePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(first.TryGetProperty(field, out _), field);
    }

    [TestMethod]
    public async Task CancellingUnknownBookingsIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/123456789");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/appointment-bookings/abc");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}

[TestClass]
public class StudioTimeTest
{
    private static StudioTime Pacific => new(TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));

    [TestMethod]
    public void SiteLocalTimeGetsTheSitesOffsetNotUtc()
    {
        // The SDK labels an offset-less wire string +00:00; the wall clock is what Mindbody meant.
        var fromSdk = new DateTimeOffset(2026, 12, 11, 7, 0, 0, TimeSpan.Zero);
        Assert.AreEqual("2026-12-11T07:00:00-08:00", Pacific.Render(fromSdk));
        Assert.AreEqual("2026-07-11T07:00:00-07:00", Pacific.Render(new DateTimeOffset(2026, 7, 11, 7, 0, 0, TimeSpan.Zero)));
    }

    [TestMethod]
    public void NonexistentSpringForwardTimeIsDetected()
    {
        Assert.IsTrue(Pacific.IsGap(new DateTime(2027, 3, 14, 2, 30, 0)));
        Assert.IsFalse(Pacific.IsGap(new DateTime(2027, 3, 14, 3, 30, 0)));
    }

    [TestMethod]
    public void DurationsCrossingTheChangeKeepTheirOwnOffsets()
    {
        var start = Pacific.ToInstant(new DateTime(2027, 3, 14, 1, 30, 0));
        Assert.AreEqual("2027-03-14T01:30:00-08:00", Pacific.RenderInstant(start));
        Assert.AreEqual("2027-03-14T03:30:00-07:00", Pacific.RenderInstant(start.AddMinutes(60))); // 02:30 does not exist
    }

    [TestMethod]
    public void DefaultRangeIsTodayAndSevenDays()
    {
        var (from, to) = StudioCatalog.ParseRange(null, null, new DateOnly(2026, 12, 9), 7);
        Assert.AreEqual(new DateOnly(2026, 12, 9), from);
        Assert.AreEqual(new DateOnly(2026, 12, 16), to);
    }

    [TestMethod]
    public void OversizedRangeIsRefusedWithAReason()
    {
        var ex = Assert.ThrowsException<StudioException>(() =>
            StudioCatalog.ParseRange("2026-01-01", "2026-12-31", new DateOnly(2026, 1, 1), 7));
        Assert.AreEqual(400, ex.StatusCode);
    }
}
