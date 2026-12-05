using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The parts of the studio integration that do not need Mindbody to be checked: time and token handling.</summary>
[TestClass]
public class StudioUnitTest
{
    private static readonly TimeZoneInfo Zone = SiteClock.Resolve("America/Los_Angeles");

    [TestMethod]
    public void AClassClockTimeGetsTheSiteOffsetOfItsOwnDay()
    {
        // Mindbody sends 07:00 site-local without an offset; the SDK reads it as UTC
        var asRead = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.Zero);
        var winter = SiteClock.FromSiteLocalClock(Zone, asRead)!.Value;
        Assert.AreEqual("2026-12-07T07:00:00-08:00", SiteClock.Format(Zone, winter));

        var summer = SiteClock.FromSiteLocalClock(Zone, new DateTimeOffset(2026, 7, 7, 7, 0, 0, TimeSpan.Zero))!.Value;
        Assert.AreEqual("2026-07-07T07:00:00-07:00", SiteClock.Format(Zone, summer));
    }

    [TestMethod]
    public void ADayStartsAtSiteMidnightAsAnInstant()
    {
        var start = SiteClock.StartOfDay(Zone, new DateOnly(2026, 12, 12));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), start);
        Assert.AreEqual(new DateOnly(2026, 12, 12), SiteClock.SiteDate(Zone, start));
    }

    [TestMethod]
    public void DaylightSavingChangesAreHandled()
    {
        // 2026-03-08 02:30 does not exist in Los Angeles
        Assert.IsFalse(SiteClock.Exists(Zone, new DateTime(2026, 3, 8, 2, 30, 0)));
        Assert.IsTrue(SiteClock.Exists(Zone, new DateTime(2026, 3, 8, 3, 30, 0)));
        // 2026-11-01 01:30 happens twice: the first is meant
        var ambiguous = SiteClock.ClockToInstant(Zone, new DateTime(2026, 11, 1, 1, 30, 0));
        Assert.AreEqual("2026-11-01T01:30:00-07:00", SiteClock.Format(Zone, ambiguous));
        // the offset of a time after the change
        var later = SiteClock.ClockToInstant(Zone, new DateTime(2026, 11, 1, 9, 0, 0));
        Assert.AreEqual("2026-11-01T09:00:00-08:00", SiteClock.Format(Zone, later));
    }

    [TestMethod]
    public void TheHostRefusesBlankSettingsWithoutEchoingValues()
    {
        var settings = new MindbodySettings { ApiKey = "key-value", SiteId = "7", Username = "user-value", Password = "  " };
        var ex = Assert.ThrowsException<InvalidOperationException>(settings.Validate);
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("key-value") || ex.Message.Contains("user-value"));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TokenHandler(Clock clock) : HttpMessageHandler
    {
        public int Issued;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref Issued);
            await Task.Delay(50, ct); // concurrent callers meet an issue in flight
            var json = $$"""{"TokenType":"Bearer","AccessToken":"token-{{n}}","Expires":"{{clock.Now.AddHours(24):o}}"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            };
        }
    }

    [TestMethod]
    public async Task TheStaffTokenIsIssuedOnceReusedAndRenewedBeforeItExpires()
    {
        var clock = new Clock();
        var handler = new TokenHandler(clock);
        var client = new MindbodyPublicApiClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "test", TimeProvider = clock });
        var tokens = new StaffTokenProvider(client,
            new MindbodySettings { ApiKey = "test", SiteId = "1", Username = "u", Password = "p" }, clock,
            NullLogger<StaffTokenProvider>.Instance);

        // many callers at once share one issue
        var first = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => tokens.GetTokenAsync(CancellationToken.None)));
        Assert.AreEqual(1, handler.Issued);
        Assert.AreEqual("token-1", first[0]);

        clock.Now = clock.Now.AddHours(10); // weeks of uptime: still valid
        Assert.AreEqual("token-1", await tokens.GetTokenAsync(CancellationToken.None));
        Assert.AreEqual(1, handler.Issued);

        clock.Now = clock.Now.AddHours(13); // inside the two-hour margin of the 24 h life: a new one before it lapses
        Assert.AreEqual("token-2", await tokens.GetTokenAsync(CancellationToken.None));

        tokens.Invalidate("token-2"); // Mindbody rejected it
        Assert.AreEqual("token-3", await tokens.GetTokenAsync(CancellationToken.None));
        Assert.AreEqual(3, handler.Issued);
    }
}
