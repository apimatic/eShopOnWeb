using System;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class SiteClockTest
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void WinterTimesCarryTheStandardOffset()
    {
        // Mindbody sends site-local wall clock; the SDK reads it as UTC, so only the wall part counts.
        var sdkValue = new DateTimeOffset(2026, 12, 11, 16, 30, 0, TimeSpan.Zero);
        Assert.AreEqual("2026-12-11T16:30:00-08:00", SiteClock.Iso(SiteClock.At(sdkValue, Pacific)));
    }

    [TestMethod]
    public void SummerTimesCarryTheDaylightOffset_PerDate()
    {
        var sdkValue = new DateTimeOffset(2027, 7, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.AreEqual("2027-07-01T09:00:00-07:00", SiteClock.Iso(SiteClock.At(sdkValue, Pacific)));
    }

    [TestMethod]
    public void ATimeSkippedByTheClockChangeMovesForward()
    {
        var gap = new DateTime(2027, 3, 14, 2, 30, 0);
        Assert.AreEqual("2027-03-14T03:30:00-07:00", SiteClock.Iso(SiteClock.At(gap, Pacific)));
    }

    [TestMethod]
    public void TheStudioClientKeyIsStableAndAlphanumeric()
    {
        var a = StudioService.ClientKey("Demo@Example.com");
        Assert.AreEqual(a, StudioService.ClientKey(" demo@example.com "));
        Assert.AreNotEqual(a, StudioService.ClientKey("other@example.com"));
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(a, "^[a-z0-9]{29}$"));
    }
}
