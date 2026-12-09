using System;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class SiteClockTest
{
    private static TimeZoneInfo LosAngeles => TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void OffsetFollowsDaylightSavingPerInstant()
    {
        var clock = new SiteClock(LosAngeles, TimeProvider.System);

        Assert.AreEqual(TimeSpan.FromHours(-8), clock.At(new DateOnly(2027, 3, 13), new TimeOnly(10, 0)).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), clock.At(new DateOnly(2027, 3, 14), new TimeOnly(10, 0)).Offset);
    }

    [TestMethod]
    public void SpringForwardGapHasNoSuchTime()
    {
        var clock = new SiteClock(LosAngeles, TimeProvider.System);

        Assert.IsNull(clock.TryAt(new DateOnly(2027, 3, 14), new TimeOnly(2, 30)));
    }

    [TestMethod]
    public void FallBackOverlapTakesTheFirstOccurrence()
    {
        var clock = new SiteClock(LosAngeles, TimeProvider.System);

        Assert.AreEqual(TimeSpan.FromHours(-7), clock.At(new DateOnly(2026, 11, 1), new TimeOnly(1, 30)).Offset);
    }

    [TestMethod]
    public void EndOfASessionAcrossDstChangeKeepsElapsedTime()
    {
        var clock = new SiteClock(LosAngeles, TimeProvider.System);
        var start = clock.At(new DateOnly(2027, 3, 14), new TimeOnly(1, 30));

        var end = clock.FromInstant(start.AddMinutes(60));

        Assert.AreEqual(new TimeOnly(3, 30), TimeOnly.FromDateTime(end.DateTime));
        Assert.AreEqual(TimeSpan.FromHours(-7), end.Offset);
    }

    [TestMethod]
    public void TodayIsTheStudioDayNotTheServerDayOrUtc()
    {
        // 2026-12-10 03:00 UTC is still the evening of 2026-12-09 in Los Angeles.
        var clock = new SiteClock(LosAngeles, new FixedTimeProvider(new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero)));

        Assert.AreEqual(new DateOnly(2026, 12, 9), clock.Today);
    }
}

public sealed class FixedTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now) => _now = now;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;
}
