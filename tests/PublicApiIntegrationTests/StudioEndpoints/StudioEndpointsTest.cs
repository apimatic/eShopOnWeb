using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Access rules and request validation, which are decided before anything is sent to Mindbody.
/// The booking flows themselves are exercised against the Mindbody sandbox, never against a stub.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2026-01-01&to=2026-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? Json("{}") : null,
        });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task ReturnsForbiddenOnStaffRoutesGivenNormalUserToken(string method, string url)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? Json("{}") : null,
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsBadRequestWithReasonGivenNoSessionType()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?from=2026-01-01&to=2026-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "sessionTypeId");
    }

    [TestMethod]
    public async Task ReturnsBadRequestWithReasonGivenNoClassId()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/class-bookings", Json("{}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "classId");
    }

    [TestMethod]
    public async Task ReturnsBadRequestWithReasonGivenNoSessionTypeOnAppointment()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/appointment-bookings", Json("{}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public void MindbodySettingsValidationNamesTheMissingKeysButNeverValues()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = "  ",
                ["Mindbody:SiteId"] = "1",
                ["Mindbody:Username"] = "u",
            })
            .Build();

        var ex = Assert.ThrowsException<InvalidOperationException>(() => MindbodySettings.Validate(config));
        StringAssert.Contains(ex.Message, "Mindbody:ApiKey");
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("Mindbody:SiteId"));
    }

    [TestMethod]
    public void SiteLocalWallTimeCarriesTheSiteOffsetAcrossDaylightSaving()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = StudioSite.FromWall(new DateTime(2026, 12, 10, 7, 0, 0), la);
        var summer = StudioSite.FromWall(new DateTime(2026, 7, 10, 7, 0, 0), la);
        Assert.AreEqual(TimeSpan.FromHours(-8), winter.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);
        Assert.AreEqual(7, winter.Hour);
    }

    [TestMethod]
    public void ProviderTimeWithoutOffsetIsReadAsSiteTimeWhateverTheHostZoneIs()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // what the SDK produces for "2026-12-10T07:00:00": the wall clock with the host's own offset
        var raw = new DateTimeOffset(new DateTime(2026, 12, 10, 7, 0, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 10, 7, 0, 0)));
        var site = StudioSite.FromProvider(raw, la);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 7, 0, 0, TimeSpan.FromHours(-8)), site);
    }

    [TestMethod]
    public void CallersDatesAreSiteLocalDays()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.IsTrue(StudioSite.TryParseDay("2026-12-10", la, out var plain));
        Assert.AreEqual(new DateOnly(2026, 12, 10), plain);
        Assert.IsTrue(StudioSite.TryParseDay("2026-12-11T03:00:00Z", la, out var utc));
        Assert.AreEqual(new DateOnly(2026, 12, 10), utc);
        Assert.IsTrue(StudioSite.TryParseDay("2026-12-10T23:30:00", la, out var local));
        Assert.AreEqual(new DateOnly(2026, 12, 10), local);
        Assert.IsFalse(StudioSite.TryParseDay("tomorrow", la, out _));
    }
}
