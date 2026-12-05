using System;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Models;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioRulesTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void SettingsMissingAnyRequiredKeyAreRefusedByName()
    {
        var problem = new MindbodySettings { ApiKey = "a", SiteId = "-99", Username = " ", Password = null }.Validate();

        StringAssert.Contains(problem, "Mindbody:Username");
        StringAssert.Contains(problem, "Mindbody:Password");
        Assert.IsFalse(problem!.Contains("Mindbody:ApiKey"));
    }

    [TestMethod]
    public void CompleteSettingsAreAcceptedAndBaseUrlIsOptional()
    {
        Assert.IsNull(new MindbodySettings { ApiKey = "a", SiteId = "-99", Username = "u", Password = "p" }.Validate());
        Assert.IsNotNull(new MindbodySettings { ApiKey = "a", SiteId = "-99", Username = "u", Password = "p", BaseUrl = "not a url" }.Validate());
    }

    [TestMethod]
    public void ClientIdIsDerivedFromTheIdentityAndStable()
    {
        var a = StudioBookings.NewClientId("DEMO@X.COM");
        Assert.AreEqual(a, StudioBookings.NewClientId("DEMO@X.COM"));
        Assert.AreNotEqual(a, StudioBookings.NewClientId("OTHER@X.COM"));
        Assert.IsTrue(a.StartsWith("ESW"));
    }

    [TestMethod]
    public void TimesCarryTheStudiosOffsetAndFollowDaylightSavingAcrossWeeks()
    {
        var winter = SiteClock.FromWall(Pacific, new DateTime(2027, 3, 13, 9, 0, 0));
        var summer = SiteClock.FromWall(Pacific, new DateTime(2027, 3, 14, 9, 0, 0));

        Assert.AreEqual("2027-03-13T09:00:00-08:00", SiteClock.Iso(winter!.Value));
        Assert.AreEqual("2027-03-14T09:00:00-07:00", SiteClock.Iso(summer!.Value));
    }

    [TestMethod]
    public void ALocalTimeThatDoesNotExistIsSkippedAndAnAmbiguousOneTakesTheEarlierOffset()
    {
        Assert.IsNull(SiteClock.FromWall(Pacific, new DateTime(2027, 3, 14, 2, 30, 0)));
        var ambiguous = SiteClock.FromWall(Pacific, new DateTime(2027, 11, 7, 1, 30, 0));
        Assert.AreEqual(TimeSpan.FromHours(-7), ambiguous!.Value.Offset);
    }

    [TestMethod]
    public void OnlyClassesShoppersCanAttendAreListed()
    {
        Assert.IsTrue(StudioCatalog.Attendable(new Class { IsCanceled = false, Active = true, IsAvailable = true, MaxCapacity = 10, TotalBooked = 3 }));
        Assert.IsFalse(StudioCatalog.Attendable(new Class { IsCanceled = true, Active = true, IsAvailable = true }));
        Assert.IsFalse(StudioCatalog.Attendable(new Class { Active = false, IsAvailable = true }));
        Assert.IsFalse(StudioCatalog.Attendable(new Class { Active = true, IsAvailable = false }));
        Assert.IsFalse(StudioCatalog.Attendable(new Class { Active = true, IsAvailable = true, MaxCapacity = 5, TotalBooked = 5 }));
    }

    [TestMethod]
    public void ASessionTypeWithoutALengthIsRefusedWithItsReason()
    {
        var ex = Assert.ThrowsException<StudioException>(() => StudioCatalog.LengthMinutes(new SessionType { Name = "Kinesis" }));
        Assert.AreEqual(422, ex.StatusCode);
    }
}
