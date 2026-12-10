using System;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Models;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class SiteClockTest
{
    private static readonly TimeZoneInfo Studio = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void OffsetFollowsTheDateAcrossDaylightSaving()
    {
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.FromWall(Studio, new DateTime(2027, 3, 13, 9, 0, 0)).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.FromWall(Studio, new DateTime(2027, 3, 14, 9, 0, 0)).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.FromWall(Studio, new DateTime(2027, 11, 6, 9, 0, 0)).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.FromWall(Studio, new DateTime(2027, 11, 7, 9, 0, 0)).Offset);
    }

    [TestMethod]
    public void ATimeInsideTheSpringForwardGapMovesAfterIt()
    {
        var shifted = SiteClock.FromWall(Studio, new DateTime(2027, 3, 14, 2, 30, 0));
        Assert.AreEqual(new DateTime(2027, 3, 14, 3, 30, 0), shifted.DateTime);
        Assert.AreEqual(TimeSpan.FromHours(-7), shifted.Offset);
    }

    [TestMethod]
    public void AWireTimeKeepsItsClockReadingWhateverOffsetTheMachineStampedOnIt()
    {
        // The SDK stamps the wire's offset-less time with the machine's offset; only the clock reading is the studio's.
        var parsedOnAMachineInPakistan = new DateTimeOffset(2026, 12, 12, 7, 0, 0, TimeSpan.FromHours(5));
        var result = SiteClock.FromWire(Studio, parsedOnAMachineInPakistan);
        Assert.AreEqual("2026-12-12T07:00:00.0000000-08:00", result.ToString("o"));
    }

    [TestMethod]
    public void AnEndAcrossTheChangeGetsItsOwnOffset()
    {
        var start = SiteClock.FromWall(Studio, new DateTime(2027, 3, 13, 23, 30, 0));
        var end = SiteClock.FromInstant(Studio, start + TimeSpan.FromHours(3));
        Assert.AreEqual(TimeSpan.FromHours(-8), start.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), end.Offset);
        Assert.AreEqual(new DateTime(2027, 3, 14, 3, 30, 0), end.DateTime);
    }

    [TestMethod]
    public void ClassRulesHideWhatShoppersCannotAttend()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        Class Make() => new()
        {
            Id = 1,
            StartDateTime = new DateTimeOffset(2026, 12, 12, 7, 0, 0, TimeSpan.Zero),
            EndDateTime = new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero),
            Active = true,
            IsCanceled = false,
            MaxCapacity = 10,
            TotalBooked = 3,
            IsAvailable = true,
        };

        Assert.IsNull(ClassRules.RefusalForShopper(Make(), Studio, now));
        Assert.IsNotNull(ClassRules.RefusalForShopper(Make() with { IsCanceled = true }, Studio, now));
        Assert.IsNotNull(ClassRules.RefusalForShopper(Make() with { Active = false }, Studio, now));
        Assert.IsNotNull(ClassRules.RefusalForShopper(Make() with { TotalBooked = 10 }, Studio, now));
        Assert.IsNotNull(ClassRules.RefusalForShopper(Make() with { IsAvailable = false }, Studio, now));
        Assert.IsNotNull(ClassRules.RefusalForShopper(Make() with { StartDateTime = new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero) }, Studio, now));

        // The front desk can still place someone in a class that is hidden from shoppers.
        Assert.IsNull(ClassRules.CommonRefusal(Make() with { Active = false }, Studio, now));
    }
}
