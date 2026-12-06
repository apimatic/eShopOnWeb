using System;
using System.Globalization;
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
/// The Mindbody calls go to the sandbox through the real SDK; credentials come from the Mindbody: settings
/// (user-secrets or environment), never from this repository.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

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

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static DateTimeOffset Parse(string iso) => DateTimeOffset.ParseExact(iso, IsoFormat, CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task StudioRoutesRequireSignIn()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/slots?sessionTypeId=200&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/studio/class-bookings", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = ShopperClient();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("/api/studio/admin/class-bookings", Json("{\"shopperUserName\":\"a@b.c\",\"classId\":1}"))).StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryIsoTimesWithOffsetAndStayInRange()
    {
        var response = await ShopperClient().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has upcoming classes");
        foreach (var c in classes)
        {
            var start = Parse(c.GetProperty("startTime").GetString()!);
            var end = Parse(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(end > start);
            Assert.IsTrue(start > DateTimeOffset.UtcNow.AddMinutes(-1), "only classes that can still be attended");
            Assert.IsTrue(start < DateTimeOffset.UtcNow.AddDays(9), "default window is today plus 7 days");
        }
    }

    [TestMethod]
    public async Task ClassRangeIsValidated()
    {
        var response = await ShopperClient().GetAsync("/api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SessionTimesListEveryDayInTheRange()
    {
        var from = DateTime.UtcNow.Date.AddDays(3);
        var to = from.AddDays(1);
        var response = await ShopperClient().GetAsync($"/api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd") }, days);
        foreach (var s in slots)
        {
            var start = Parse(s.GetProperty("startTime").GetString()!);
            var end = Parse(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(60), end - start);
        }
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsRefusedWithAReason()
    {
        var response = await ShopperClient().GetAsync("/api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "session type");
    }

    [TestMethod]
    public async Task AdministratorSeesTrainersWithContactDetails()
    {
        var response = await AdminClient().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("address").ValueKind == JsonValueKind.String), "staff-token reads are not masked");
    }

    [TestMethod]
    public async Task FirstBookingWithoutClientDetailsIsRefused()
    {
        var response = await AdminClient().PostAsync("/api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public void SiteClockKeepsDaylightSavingPerInstant()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = SiteClock.FromSiteWall(new DateTime(2026, 12, 8, 10, 0, 0), la);
        var summer = SiteClock.FromSiteWall(new DateTime(2026, 7, 8, 10, 0, 0), la);
        Assert.AreEqual(TimeSpan.FromHours(-8), winter.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);
        Assert.AreEqual("2026-12-08T10:00:00-08:00", SiteClock.Iso(winter, la));
        Assert.AreEqual("2026-12-08T10:00:00-08:00", SiteClock.Iso(new DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero), la));
    }

    [TestMethod]
    public void MindbodySettingsMustAllBePresentExceptBaseUrl()
    {
        var validator = new MindbodySettingsValidator();
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" }).Succeeded);
        Assert.IsFalse(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = " " }).Succeeded);
        Assert.IsFalse(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "nope" }).Succeeded);
    }
}
