using System;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioSettingsAndClockTest
{
    private readonly MindbodyOptionsValidator _validator = new();

    private static MindbodyOptions Valid() => new()
    {
        ApiKey = "k",
        SiteId = "-99",
        Username = "u",
        Password = "p",
    };

    [TestMethod]
    public void AcceptsAllFourCredentialParts()
        => Assert.IsTrue(_validator.Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void RefusesAMissingOrBlankPartEachOnItsOwn()
    {
        foreach (var broken in new Action<MindbodyOptions>[]
                 {
                     o => o.ApiKey = null, o => o.SiteId = " ", o => o.Username = "", o => o.Password = "  ",
                 })
        {
            var options = Valid();
            broken(options);
            Assert.IsFalse(_validator.Validate(null, options).Succeeded);
        }
    }

    [TestMethod]
    public void BaseUrlIsOptionalButMustBeAbsoluteWhenSet()
    {
        var options = Valid();
        options.BaseUrl = "not a url";
        Assert.IsFalse(_validator.Validate(null, options).Succeeded);
        options.BaseUrl = "https://example.test/";
        Assert.IsTrue(_validator.Validate(null, options).Succeeded);
    }

    [TestMethod]
    public void SiteTimesCarryTheOffsetOfThatDayAcrossAClockChange()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = SiteClock.ToSite(new DateTime(2026, 1, 15, 9, 0, 0), la);
        var summer = SiteClock.ToSite(new DateTime(2026, 7, 15, 9, 0, 0), la);
        Assert.AreEqual(TimeSpan.FromHours(-8), winter.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);
        Assert.AreEqual(9, winter.Hour);
    }
}
