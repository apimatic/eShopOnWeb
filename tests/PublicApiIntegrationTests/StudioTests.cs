using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests;

[TestClass]
public class StudioTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void SiteWallClockCarriesTheSiteOffsetOnBothSidesOfDst()
    {
        var winter = SiteClock.FromWallClock(Pacific, new DateTime(2027, 3, 13, 9, 0, 0));
        var summer = SiteClock.FromWallClock(Pacific, new DateTime(2027, 3, 14, 9, 0, 0));
        Assert.AreEqual(TimeSpan.FromHours(-8), winter.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);
        Assert.AreEqual(new DateTime(2027, 3, 14, 16, 0, 0), summer.UtcDateTime);
    }

    [TestMethod]
    public void ValueStampedWithTheMachineOffsetIsReadAsSiteWallClock()
    {
        // The SDK parses an offset-less "2026-12-16T09:15:00" with the offset of the machine it runs on.
        var stamped = new DateTimeOffset(2026, 12, 16, 9, 15, 0, TimeSpan.FromHours(5));
        var fixedUp = SiteClock.FromOffsetless(Pacific, stamped);
        Assert.AreEqual("2026-12-16T09:15:00-08:00", fixedUp.ToString("yyyy-MM-ddTHH:mm:sszzz"));
    }

    [TestMethod]
    public void NonexistentAndAmbiguousWallClockTimesStillGetAnOffset()
    {
        var gap = SiteClock.FromWallClock(Pacific, new DateTime(2027, 3, 14, 2, 30, 0));
        Assert.AreEqual(TimeSpan.FromHours(-7), gap.Offset);
        var twice = SiteClock.FromWallClock(Pacific, new DateTime(2027, 11, 7, 1, 30, 0));
        Assert.AreEqual(TimeSpan.FromHours(-7), twice.Offset);
    }

    [TestMethod]
    public void SettingsReportMissingKeysByNameOnly()
    {
        var problems = new MindbodySettings { ApiKey = "x", Username = " " }.Problems();
        CollectionAssert.AreEquivalent(
            new[] { "Mindbody:Username", "Mindbody:Password", "Mindbody:SiteId (must be a number)" },
            (System.Collections.ICollection)problems);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class IssuingHandler : HttpMessageHandler
    {
        public int Issued { get; private set; }
        public Clock Clock { get; init; } = null!;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Issued++;
            var json = $$"""{"TokenType":"Bearer","AccessToken":"token-{{Issued}}","Expires":"{{Clock.Now.AddHours(24):O}}"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    [TestMethod]
    public async Task StaffTokenIsIssuedAgainBeforeItExpiresNotAfter()
    {
        var clock = new Clock();
        var handler = new IssuingHandler { Clock = clock };
        var client = new MindbodyPublicApiClient(new HttpClient(handler), new MindbodyPublicApiClientOptions { ApiKey = "test", TimeProvider = clock });
        var settings = Options.Create(new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" });
        var provider = new StaffTokenProvider(client, settings, NullLogger<StaffTokenProvider>.Instance, clock);

        Assert.AreEqual("token-1", await provider.GetAsync(default));
        Assert.AreEqual("token-1", await provider.GetAsync(default));
        Assert.AreEqual(1, handler.Issued);

        clock.Now = clock.Now.AddHours(23).AddMinutes(45);   // 15 minutes of life left: inside the refresh margin
        Assert.AreEqual("token-2", await provider.GetAsync(default));

        // A token the studio refused is replaced once, however many callers saw the refusal.
        var replaced = await provider.ReplaceAsync("token-2", default);
        Assert.AreEqual("token-3", replaced);
        Assert.AreEqual("token-3", await provider.ReplaceAsync("token-2", default));
        Assert.AreEqual(3, handler.Issued);
    }
}
