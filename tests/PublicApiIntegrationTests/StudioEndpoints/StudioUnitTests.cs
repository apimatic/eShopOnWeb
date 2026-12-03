using System;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioUnitTests
{
    private static readonly TimeZoneInfo LosAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static MindbodySettings Valid() => new() { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" };

    [TestMethod]
    public void SettingsWithEveryCredentialAreAccepted()
    {
        Assert.IsTrue(new MindbodySettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [DataTestMethod]
    [DataRow("ApiKey")]
    [DataRow("SiteId")]
    [DataRow("Username")]
    [DataRow("Password")]
    public void ABlankCredentialStopsTheHostStarting(string key)
    {
        var s = Valid();
        typeof(MindbodySettings).GetProperty(key)!.SetValue(s, "  ");
        var result = new MindbodySettingsValidator().Validate(null, s);
        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, $"Mindbody:{key}");
    }

    [TestMethod]
    public void BaseUrlIsOptionalButMustBeAnAbsoluteUrlWhenSet()
    {
        var s = Valid();
        Assert.IsTrue(new MindbodySettingsValidator().Validate(null, s).Succeeded);
        s.BaseUrl = "http://localhost:1234";
        Assert.IsTrue(new MindbodySettingsValidator().Validate(null, s).Succeeded);
        s.BaseUrl = "not a url";
        Assert.IsTrue(new MindbodySettingsValidator().Validate(null, s).Failed);
    }

    [TestMethod]
    public void MindbodyWallClockTimesGetTheStudiosOffsetNotTheServers()
    {
        // The SDK reads an offset-less time with this machine's offset; only the wall clock is meaningful.
        var parsed = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.FromHours(5));
        var summer = SiteTime.FromMindbody(parsed, LosAngeles);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);
        Assert.AreEqual(9, summer.Hour);
        var winter = SiteTime.FromMindbody(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), LosAngeles);
        Assert.AreEqual(TimeSpan.FromHours(-8), winter.Offset);
    }

    [TestMethod]
    public void ARequestedTimeWithAnOffsetIsAnInstantAndWithoutOneIsStudioTime()
    {
        Assert.IsTrue(SiteTime.TryParseInstant("2026-12-07T18:30:00Z", LosAngeles, out var utc));
        Assert.AreEqual(new DateTime(2026, 12, 7, 10, 30, 0), utc.DateTime);
        Assert.AreEqual(TimeSpan.FromHours(-8), utc.Offset);

        Assert.IsTrue(SiteTime.TryParseInstant("2026-12-07T10:30:00", LosAngeles, out var local));
        Assert.AreEqual(utc, local);
        Assert.IsFalse(SiteTime.TryParseInstant("2026-12-07", LosAngeles, out _));
        Assert.IsFalse(SiteTime.TryParseInstant("soon", LosAngeles, out _));
    }

    [TestMethod]
    public void TheDayAfterTheClocksGoForwardHasTheNewOffset()
    {
        var before = SiteTime.ToOffset(new DateTime(2027, 3, 13, 12, 0, 0), LosAngeles);
        var after = SiteTime.ToOffset(new DateTime(2027, 3, 14, 12, 0, 0), LosAngeles);
        Assert.AreEqual(TimeSpan.FromHours(-8), before.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), after.Offset);
        Assert.AreEqual(23, (after.UtcDateTime - before.UtcDateTime).TotalHours);
    }
}
