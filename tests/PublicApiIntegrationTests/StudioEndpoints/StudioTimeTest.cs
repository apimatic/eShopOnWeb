using System;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioTimeTest
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void WallClockGetsTheOffsetInForceOnThatDay()
    {
        Assert.AreEqual(TimeSpan.FromHours(-8), StudioTime.FromWall(new DateTime(2026, 12, 14, 9, 0, 0), Zone)!.Value.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), StudioTime.FromWall(new DateTime(2027, 7, 14, 9, 0, 0), Zone)!.Value.Offset);
    }

    [TestMethod]
    public void ATimeThatDoesNotExistIsDropped()
    {
        Assert.IsNull(StudioTime.FromWall(new DateTime(2027, 3, 14, 2, 30, 0), Zone));
    }

    [TestMethod]
    public void AnAmbiguousTimeTakesTheFirstOccurrence()
    {
        Assert.AreEqual(TimeSpan.FromHours(-7), StudioTime.FromWall(new DateTime(2027, 11, 7, 1, 30, 0), Zone)!.Value.Offset);
    }

    [TestMethod]
    public void ASdkValueLabelledUtcIsReadAsSiteWallClock()
    {
        var sdk = new DateTimeOffset(2026, 12, 14, 7, 0, 0, TimeSpan.Zero); // what the SDK makes of "2026-12-14T07:00:00"
        var result = StudioTime.FromSdkWall(sdk, Zone)!.Value;
        Assert.AreEqual("2026-12-14T07:00:00-08:00", result.ToString("yyyy-MM-ddTHH:mm:sszzz"));
    }

    [TestMethod]
    public void DateOnlyQueriesAreSentAtNoonUtc()
    {
        var q = StudioTime.QueryDate(new DateOnly(2026, 12, 14));
        Assert.AreEqual(new DateTime(2026, 12, 14, 12, 0, 0), q.UtcDateTime);
    }

    [TestMethod]
    public void SettingsRefuseBlankValues()
    {
        var v = new MindbodySettingsValidator();
        Assert.IsTrue(v.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" }).Succeeded);
        Assert.IsFalse(v.Validate(null, new MindbodySettings { ApiKey = " ", SiteId = "1", Username = "u", Password = "p" }).Succeeded);
        Assert.IsFalse(v.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "nope" }).Succeeded);
    }
}
