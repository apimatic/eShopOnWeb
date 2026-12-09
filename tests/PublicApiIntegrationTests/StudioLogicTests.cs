using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>Pure-logic tests of the studio integration (no Mindbody traffic).</summary>
[TestClass]
public class StudioLogicTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (k, v) in values) dict[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [TestMethod]
    public void Settings_refuse_to_load_when_a_required_value_is_blank()
    {
        var ex = Assert.ThrowsException<InvalidOperationException>(() => MindbodySettings.Load(Config(
            ("Mindbody:ApiKey", "k"), ("Mindbody:SiteId", "1"), ("Mindbody:Username", "  "), ("Mindbody:Password", "p"))));
        StringAssert.Contains(ex.Message, "Mindbody:Username");
    }

    [TestMethod]
    public void Settings_keep_the_base_url_verbatim_and_treat_it_as_optional()
    {
        var withUrl = MindbodySettings.Load(Config(("Mindbody:ApiKey", "k"), ("Mindbody:SiteId", "1"),
            ("Mindbody:Username", "u"), ("Mindbody:Password", "p"), ("Mindbody:BaseUrl", "http://localhost:9000/mock/")));
        Assert.AreEqual("http://localhost:9000/mock/", withUrl.BaseUrl);

        var without = MindbodySettings.Load(Config(("Mindbody:ApiKey", "k"), ("Mindbody:SiteId", "1"),
            ("Mindbody:Username", "u"), ("Mindbody:Password", "p")));
        Assert.IsNull(without.BaseUrl);
    }

    [TestMethod]
    public void Settings_refuse_a_base_url_that_is_not_absolute()
    {
        Assert.ThrowsException<InvalidOperationException>(() => MindbodySettings.Load(Config(("Mindbody:ApiKey", "k"),
            ("Mindbody:SiteId", "1"), ("Mindbody:Username", "u"), ("Mindbody:Password", "p"), ("Mindbody:BaseUrl", "not a url"))));
    }

    [TestMethod]
    public void NewId_is_deterministic_per_user_and_ignores_case()
    {
        Assert.AreEqual(StudioService.NewId("Shopper@Example.com"), StudioService.NewId(" shopper@example.com "));
        Assert.AreNotEqual(StudioService.NewId("a@example.com"), StudioService.NewId("b@example.com"));
    }

    [TestMethod]
    public void Wall_clock_times_get_the_site_offset_not_utc()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = StudioSiteClock.FromWallClock(new DateTime(2026, 12, 14, 9, 0, 0), zone);
        var summer = StudioSiteClock.FromWallClock(new DateTime(2026, 7, 14, 9, 0, 0), zone);
        Assert.AreEqual("2026-12-14T09:00:00-08:00", StudioSiteClock.Iso(winter));
        Assert.AreEqual("2026-07-14T09:00:00-07:00", StudioSiteClock.Iso(summer));
    }
}
