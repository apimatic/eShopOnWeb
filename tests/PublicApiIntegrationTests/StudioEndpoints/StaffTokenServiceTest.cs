using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The staff token must keep working for weeks: renewed before it expires, re-issued after 7 renewals.</summary>
[TestClass]
public class StaffTokenServiceTest
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Calls = new();
        public Clock Clock = null!;
        private int _n;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
            var expires = Clock.Now.AddHours(24).ToString("o");
            string json;
            if (path.EndsWith("/issue")) { Calls.Add("issue"); json = $"{{\"AccessToken\":\"tok{++_n}\",\"Expires\":\"{expires}\",\"TokenType\":\"Bearer\"}}"; }
            else { Calls.Add("renew"); json = $"{{\"AccessToken\":\"tok{++_n}\",\"Expiration\":\"{expires}\"}}"; }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [TestMethod]
    public async Task RenewsBeforeExpiryThenReissuesAfterSevenRenewals()
    {
        var clock = new Clock();
        var stub = new Stub { Clock = clock };
        var client = new MindbodyPublicApiClient(new HttpClient(stub),
            new MindbodyPublicApiClientOptions { ApiKey = "test", TimeProvider = clock });
        var settings = new StaticMonitor(new MindbodySettings { ApiKey = "test", SiteId = "1", Username = "u", Password = "p" });
        var service = new StaffTokenService(client, settings, clock, NullLogger<StaffTokenService>.Instance);

        var first = await service.GetAsync(default);
        Assert.AreEqual(first, await service.GetAsync(default));        // cached
        CollectionAssert.AreEqual(new[] { "issue" }, stub.Calls);

        for (var i = 0; i < 7; i++)
        {
            clock.Now = clock.Now.AddHours(23.7);                         // inside the last 30 minutes
            await service.GetAsync(default);
        }
        Assert.AreEqual(7, stub.Calls.FindAll(x => x == "renew").Count);

        clock.Now = clock.Now.AddHours(23.7);                             // renewals used up
        await service.GetAsync(default);
        Assert.AreEqual("issue", stub.Calls[^1]);
        Assert.AreEqual(2, stub.Calls.FindAll(x => x == "issue").Count);
    }

    private sealed class StaticMonitor(MindbodySettings value) : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue => value;
        public MindbodySettings Get(string? name) => value;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }
}
