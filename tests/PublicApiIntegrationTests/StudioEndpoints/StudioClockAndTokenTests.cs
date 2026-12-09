using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioClockAndTokenTests
{
    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public int Issued;
        public Func<DateTimeOffset> ExpiresAt { get; set; } = () => DateTimeOffset.UtcNow.AddHours(24);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref Issued);
            var json = $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"token-{n}\",\"Expires\":\"{ExpiresAt():O}\"}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static (StaffTokenProvider Provider, StubHandler Handler, FakeClock Clock) NewProvider()
    {
        var clock = new FakeClock();
        var handler = new StubHandler { ExpiresAt = () => clock.Now.AddHours(24) };
        var client = new MindbodyPublicApiClient(new HttpClient(handler), new MindbodyPublicApiClientOptions { ApiKey = "test-key" });
        var settings = new MindbodySettings { ApiKey = "test-key", SiteId = "123", Username = "u", Password = "p" };
        return (new StaffTokenProvider(client, settings, clock, NullLogger<StaffTokenProvider>.Instance), handler, clock);
    }

    [TestMethod]
    public async Task StaffTokenIsReusedThenReissuedBeforeItExpires()
    {
        var (provider, handler, clock) = NewProvider();

        Assert.AreEqual("token-1", await provider.GetAsync(CancellationToken.None));
        clock.Now = clock.Now.AddHours(10);
        Assert.AreEqual("token-1", await provider.GetAsync(CancellationToken.None));   // still valid: no new issue
        Assert.AreEqual(1, handler.Issued);

        clock.Now = clock.Now.AddHours(13).AddMinutes(50);                              // inside the 15 minute margin of the 24h expiry
        Assert.AreEqual("token-2", await provider.GetAsync(CancellationToken.None));
        Assert.AreEqual(2, handler.Issued);

        // weeks later the app is still working: every expiry is followed by a fresh token
        for (var day = 0; day < 21; day++)
        {
            clock.Now = clock.Now.AddHours(24);
            Assert.IsFalse(string.IsNullOrEmpty(await provider.GetAsync(CancellationToken.None)));
        }
    }

    [TestMethod]
    public async Task ConcurrentCallersShareOneTokenIssue()
    {
        var (provider, handler, _) = NewProvider();

        var tasks = new List<Task<string>>();
        for (var i = 0; i < 20; i++) tasks.Add(provider.GetAsync(CancellationToken.None));
        var tokens = await Task.WhenAll(tasks);

        Assert.AreEqual(1, handler.Issued);
        foreach (var t in tokens) Assert.AreEqual("token-1", t);
    }

    [TestMethod]
    public void SiteTimesCarryTheStudioOffsetAcrossDaylightSaving()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = SiteClock.FromSiteLocal(new DateTime(2026, 12, 9, 9, 15, 0), la);
        var summer = SiteClock.FromSiteLocal(new DateTime(2026, 7, 9, 9, 15, 0), la);
        Assert.AreEqual(TimeSpan.FromHours(-8), winter!.Value.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer!.Value.Offset);

        Assert.IsNull(SiteClock.FromSiteLocal(new DateTime(2026, 3, 8, 2, 30, 0), la), "02:30 does not exist on the spring-forward day");
        var ambiguous = SiteClock.FromSiteLocal(new DateTime(2026, 11, 1, 1, 30, 0), la);
        Assert.AreEqual(TimeSpan.FromHours(-7), ambiguous!.Value.Offset, "the earlier of the two 01:30 times");
    }

    [TestMethod]
    public void MissingMindbodySettingsStopStartupAndNameTheKeysOnly()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = "secret-value",
            ["Mindbody:SiteId"] = "  ",
        }).Build();

        var ex = Assert.ThrowsException<InvalidOperationException>(() => MindbodySettings.Load(config));
        StringAssert.Contains(ex.Message, "Mindbody:SiteId");
        StringAssert.Contains(ex.Message, "Mindbody:Username");
        Assert.IsFalse(ex.Message.Contains("secret-value"));
    }
}
