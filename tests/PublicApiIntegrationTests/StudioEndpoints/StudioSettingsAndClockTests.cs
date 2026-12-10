using System;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioSettingsAndClockTests
{
    private static MindbodySettings Read(params (string Key, string? Value)[] values)
    {
        var data = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var (k, v) in values) data["Mindbody:" + k] = v;
        return MindbodySettings.Read(new ConfigurationBuilder().AddInMemoryCollection(data).Build());
    }

    [TestMethod]
    public void SettingsAreReadFromTheMindbodySectionKeys()
    {
        var settings = Read(("ApiKey", "k"), ("SiteId", "s"), ("Username", "u"), ("Password", "p"), ("BaseUrl", "https://example.test/base"));
        Assert.IsNull(settings.Validate());
        Assert.AreEqual("k", settings.ApiKey);
        Assert.AreEqual("s", settings.SiteId);
        Assert.AreEqual("u", settings.Username);
        Assert.AreEqual("p", settings.Password);
        Assert.AreEqual("https://example.test/base", settings.BaseUrl);
    }

    [TestMethod]
    public void AMissingOrBlankSettingIsNamed_ButNeverItsValue()
    {
        var problem = Read(("ApiKey", "  "), ("SiteId", "s"), ("Username", "u-secret"), ("Password", null)).Validate();
        Assert.IsNotNull(problem);
        StringAssert.Contains(problem, "Mindbody:ApiKey");
        StringAssert.Contains(problem, "Mindbody:Password");
        Assert.IsFalse(problem.Contains("Mindbody:SiteId"));
        Assert.IsFalse(problem.Contains("u-secret"));
    }

    [TestMethod]
    public void BaseUrlIsOptionalButMustBeAbsoluteWhenSet()
    {
        Assert.IsNull(Read(("ApiKey", "k"), ("SiteId", "s"), ("Username", "u"), ("Password", "p")).Validate());
        StringAssert.Contains(Read(("ApiKey", "k"), ("SiteId", "s"), ("Username", "u"), ("Password", "p"), ("BaseUrl", "not a url")).Validate(), "Mindbody:BaseUrl");
    }

    [TestMethod]
    public void SiteWallClockTimesCarryTheSiteOffset_IncludingAcrossAClockChange()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.FromSiteWallClock(new DateTime(2027, 3, 13, 7, 0, 0), zone).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.FromSiteWallClock(new DateTime(2027, 3, 15, 7, 0, 0), zone).Offset);
        Assert.AreEqual("2027-03-13T07:00:00-08:00", SiteClock.FromSiteWallClock(new DateTime(2027, 3, 13, 7, 0, 0), zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz"));
        // an instant is re-expressed, not re-read
        var utc = new DateTimeOffset(2027, 3, 14, 12, 0, 0, TimeSpan.Zero);
        Assert.AreEqual(5, SiteClock.ToSite(utc, zone).Hour);
    }
}
