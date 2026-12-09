using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The app runs for weeks: the staff token must be replaced before it lapses. A stub at the HTTP seam.</summary>
[TestClass]
public class StaffTokenProviderTest
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Stub : HttpMessageHandler
    {
        public int Issued;
        public Clock Clock = null!;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref Issued);
            var body = $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"token-{n}\",\"Expires\":\"{Clock.Now.AddHours(24):O}\",\"User\":{{\"Id\":1,\"Type\":\"Staff\"}}}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    [TestMethod]
    public async Task TokenIsReusedWhileValidAndReplacedBeforeItLapses()
    {
        var clock = new Clock();
        var stub = new Stub { Clock = clock };
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions { ApiKey = "k", TimeProvider = clock });
        var settings = Options.Create(new MindbodySettings { ApiKey = "k", SiteId = "test-site", Username = "u", Password = "p" });
        var provider = new StaffTokenProvider(client, settings, NullLogger<StaffTokenProvider>.Instance, clock);

        // concurrent first use: one issue, one token
        var first = await Task.WhenAll(provider.GetAsync(default), provider.GetAsync(default), provider.GetAsync(default));
        Assert.AreEqual(1, stub.Issued);
        Assert.IsTrue(first.All(t => t == "token-1"));

        clock.Now = clock.Now.AddHours(12);
        Assert.AreEqual("token-1", await provider.GetAsync(default));

        clock.Now = clock.Now.AddHours(11.6); // within the margin of expiry
        Assert.AreEqual("token-2", await provider.GetAsync(default));

        // a token the provider rejected is dropped; a newer one is kept
        await provider.InvalidateAsync("token-1", default);
        Assert.AreEqual("token-2", await provider.GetAsync(default));
        await provider.InvalidateAsync("token-2", default);
        Assert.AreEqual("token-3", await provider.GetAsync(default));
    }
}
