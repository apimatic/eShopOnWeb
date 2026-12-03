using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioTests
{
    private static readonly TimeZoneInfo LosAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void TimesCarryTheirUtcOffsetAcrossDaylightSaving()
    {
        var winter = SiteTime.FromLocal(new DateTime(2026, 12, 8, 6, 20, 0), LosAngeles);
        var summer = SiteTime.FromLocal(new DateTime(2026, 7, 8, 6, 20, 0), LosAngeles);
        Assert.AreEqual("2026-12-08T06:20:00-08:00", SiteTime.Iso(winter));
        Assert.AreEqual("2026-07-08T06:20:00-07:00", SiteTime.Iso(summer));
    }

    [TestMethod]
    public void ProviderWallClockIsSiteLocalWhateverOffsetTheSdkAttached()
    {
        var read = new DateTimeOffset(2026, 12, 8, 6, 20, 0, TimeSpan.FromHours(5));
        Assert.AreEqual("2026-12-08T06:20:00-08:00", SiteTime.Iso(SiteTime.FromProvider(read, LosAngeles)));
    }

    [TestMethod]
    public void DatesParseAsDatesOrOffsetDateTimes()
    {
        Assert.IsTrue(SiteTime.TryParseDate("2026-12-08", LosAngeles, out var d));
        Assert.AreEqual(new DateOnly(2026, 12, 8), d);
        Assert.IsTrue(SiteTime.TryParseDate("2026-12-09T03:00:00Z", LosAngeles, out d));
        Assert.AreEqual(new DateOnly(2026, 12, 8), d);
        Assert.IsFalse(SiteTime.TryParseDate("tomorrow", LosAngeles, out _));
    }

    [TestMethod]
    public void SessionTimeGridParses()
    {
        Assert.AreEqual(new TimeOnly(6, 30), StudioCatalogService.ParseTimeOfDay("06:30:00"));
        Assert.IsNull(StudioCatalogService.ParseTimeOfDay("not a time"));
    }

    [TestMethod]
    public void BlankMindbodyCredentialPartsAreRefused()
    {
        var o = new MindbodyOptions { ApiKey = "k", SiteId = "s", Username = "u", Password = "  " };
        Assert.ThrowsException<InvalidOperationException>(() => MindbodyOptions.Validate(o));
        o.Password = "p";
        MindbodyOptions.Validate(o);
        o.BaseUrl = "not a url";
        Assert.ThrowsException<InvalidOperationException>(() => MindbodyOptions.Validate(o));
    }

    [TestMethod]
    public async Task StudioEndpointsNeedAToken()
    {
        var client = ProgramTest.NewClient;
        foreach (var path in new[] { "/api/studio/classes", "/api/studio/slots", "/api/studio/admin/trainers" })
        {
            var response = await client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, path);
        }
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var post = await client.PostAsync("/api/studio/admin/class-bookings", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task ABookingIdThatIsNotANumberIsABadRequest()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.DeleteAsync("/api/studio/class-bookings/abc")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.DeleteAsync("/api/studio/appointment-bookings/abc")).StatusCode);
    }
}
