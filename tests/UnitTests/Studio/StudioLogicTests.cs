using System;
using Microsoft.eShopWeb.PublicApi.Studio;
using MindbodyPublicApi.Models;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Studio;

public class StudioLogicTests
{
    private static TimeZoneInfo LosAngeles => TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [Fact]
    public void ProviderWallClockIsPlacedInTheStudiosZoneWithThatDaysOffset()
    {
        // Mindbody sends the studio's wall clock; the SDK labels it UTC.
        var winter = StudioClock.FromProvider(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero), LosAngeles);
        Assert.Equal(TimeSpan.FromHours(-8), winter.Offset);
        Assert.Equal(new DateTime(2026, 12, 14, 9, 0, 0), winter.DateTime);

        var summer = StudioClock.FromProvider(new DateTimeOffset(2026, 7, 14, 9, 0, 0, TimeSpan.Zero), LosAngeles);
        Assert.Equal(TimeSpan.FromHours(-7), summer.Offset);
    }

    [Fact]
    public void ANonexistentClockChangeTimeMovesForward()
    {
        var t = StudioClock.FromWallClock(new DateTime(2026, 3, 8, 2, 30, 0), LosAngeles);
        Assert.Equal(new DateTime(2026, 3, 8, 3, 30, 0), t.DateTime);
    }

    [Theory]
    [InlineData("06:30:00", 6, 30)]
    [InlineData("18:00", 18, 0)]
    [InlineData("2026-12-14T07:15:00", 7, 15)]
    public void SessionTimesParseAsATimeOfDay(string text, int hour, int minute)
    {
        Assert.True(StudioSlotService.TryParseTimeOfDay(text, out var t));
        Assert.Equal(new TimeSpan(hour, minute, 0), t);
    }

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    public void UnreadableSessionTimesAreRefused(string text) =>
        Assert.False(StudioSlotService.TryParseTimeOfDay(text, out _));

    [Fact]
    public void TheClientReferenceIsStableAlphanumericAndPerShopper()
    {
        var a = StudioClientService.NewIdFor("a@example.com");
        Assert.Equal(a, StudioClientService.NewIdFor("a@example.com"));
        Assert.NotEqual(a, StudioClientService.NewIdFor("b@example.com"));
        Assert.Equal(20, a.Length);
        Assert.Matches("^[A-Za-z0-9]+$", a);
    }

    [Fact]
    public void ShopperKeyIsTheLowerCasedJwtName()
    {
        Assert.Equal("a@example.com", StudioClientService.ShopperKey(" A@Example.com "));
        Assert.Throws<StudioException>(() => StudioClientService.ShopperKey(null));
    }

    [Fact]
    public void ShoppersSeeOnlyClassesTheyCanAttend()
    {
        var zone = LosAngeles;
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        Class Make(Action<Class>? tweak = null) => new()
        {
            Id = 1,
            StartDateTime = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero),
            EndDateTime = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero),
            MaxCapacity = 10,
            TotalBooked = 3,
        };

        Assert.True(StudioClassService.IsOfferedToShoppers(Make(), now, zone));
        Assert.False(StudioClassService.IsOfferedToShoppers(Make() with { IsCanceled = true }, now, zone));
        Assert.False(StudioClassService.IsOfferedToShoppers(Make() with { Active = false }, now, zone));
        Assert.False(StudioClassService.IsOfferedToShoppers(Make() with { IsAvailable = false }, now, zone));
        Assert.False(StudioClassService.IsOfferedToShoppers(Make() with { TotalBooked = 10 }, now, zone));
        Assert.False(StudioClassService.IsOfferedToShoppers(
            Make() with { StartDateTime = new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero) }, now, zone)); // 03:00 studio time, already started

        // staff may place a shopper in a class the app does not show shoppers, but not a full or cancelled one
        Assert.True(StudioClassService.IsOpenToStaff(Make() with { Active = false }, now, zone));
        Assert.False(StudioClassService.IsOpenToStaff(Make() with { IsCanceled = true }, now, zone));
        Assert.False(StudioClassService.IsOpenToStaff(Make() with { TotalBooked = 10 }, now, zone));
    }

    [Fact]
    public void ABlankMindbodySettingStopsTheHostFromStarting()
    {
        var validator = new MindbodySettingsValidator();
        var ok = new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" };
        Assert.True(validator.Validate(null, ok).Succeeded);
        Assert.True(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = " " }).Failed);
        Assert.True(validator.Validate(null, new MindbodySettings()).Failed);
        Assert.True(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "not a url" }).Failed);
        Assert.True(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "http://localhost:9000" }).Succeeded);
    }
}
