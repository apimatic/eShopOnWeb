using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These talk to the real Mindbody sandbox through the app (credentials come from the Mindbody: configuration
/// section, loaded from user-secrets). Mindbody is never stubbed. A sandbox outage answers 503 and the test is
/// inconclusive rather than failed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());

    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static void InconclusiveWhenSandboxDown(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway)
            Assert.Inconclusive("The Mindbody sandbox is unavailable right now.");
    }

    [TestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task RequiresSignIn(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Json(new { });
        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotReadTrainers()
    {
        var response = await Shopper().GetAsync("api/studio/admin/trainers");

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotBookForAnotherShopper()
    {
        var response = await Shopper().PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "x", classId = 1 }));

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesTrainersWithContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        InconclusiveWhenSandboxDown(response);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.TryGetProperty("trainers", out var trainers));
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(doc.RootElement.GetProperty("complete").GetBoolean());
    }

    [TestMethod]
    public async Task ClassTimesCarryAUtcOffsetAndNeverStaffContactData()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        InconclusiveWhenSandboxDown(response);
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        using var doc = JsonDocument.Parse(text);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var value = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(value, out _) && (value.EndsWith("Z") || value.LastIndexOf('+') > 10 || value.LastIndexOf('-') > 10), value);
            }

            Assert.IsFalse(c.TryGetProperty("staff", out _));
            Assert.IsFalse(c.TryGetProperty("email", out _));
        }
    }

    [TestMethod]
    [DataRow("from=2030-02-01&to=2030-01-01")]
    [DataRow("from=nonsense")]
    [DataRow("from=2030-01-01&to=2031-01-01")]
    public async Task BadClassRangeIsAFourHundred(string query)
    {
        var response = await Shopper().GetAsync("api/studio/classes?" + query);
        InconclusiveWhenSandboxDown(response);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task FirstBookingWithoutProfileDetailsIsRefusedWithAReason()
    {
        var response = await Shopper().PostAsync("api/studio/class-bookings", Json(new { classId = 0 }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var response = await Shopper().DeleteAsync("api/studio/class-bookings/999999999");
        InconclusiveWhenSandboxDown(response);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public void MindbodySettingsNeedEveryKey()
    {
        var ok = new MindbodyOptions { ApiKey = "a", SiteId = "b", Username = "c", Password = "d" };
        Assert.IsTrue(MindbodyOptions.IsValid(ok));
        Assert.IsFalse(MindbodyOptions.IsValid(new MindbodyOptions { ApiKey = " ", SiteId = "b", Username = "c", Password = "d" }));
        Assert.IsFalse(MindbodyOptions.IsValid(new MindbodyOptions { ApiKey = "a", SiteId = "b", Username = "c", Password = "" }));
        ok.BaseUrl = "not a url";
        Assert.IsFalse(MindbodyOptions.IsValid(ok));
        ok.BaseUrl = "https://example.test/";
        Assert.IsTrue(MindbodyOptions.IsValid(ok));
    }

    [TestMethod]
    public void SiteWallClockTimesGetTheSiteOffset()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        // the SDK reads offset-less text as UTC: 09:00 there is 09:00 at the site
        var parsed = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
        var site = StudioClock.ToSite(parsed, zone);

        Assert.AreEqual(TimeSpan.FromHours(-4), site.Offset);
        Assert.AreEqual(9, site.Hour);
        Assert.AreEqual("2026-07-01T09:00:00.0000000-04:00", site.ToString("o"));
        Assert.AreEqual(TimeSpan.FromHours(-5), StudioClock.AtSite(new DateOnly(2026, 12, 1), TimeSpan.FromHours(9), zone).Offset);
    }
}
