using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StaffTokenProviderTest
{
    private sealed class Handler : HttpMessageHandler
    {
        public int Issued;
        public int Renewed;
        public bool FailRenew;
        public bool FailIssue;
        private readonly FixedTimeProvider _clock;

        public Handler(FixedTimeProvider clock) => _clock = clock;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(HttpStatusCode code, string body) =>
                new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request };

            if (path.EndsWith("/usertoken/issue", StringComparison.OrdinalIgnoreCase))
            {
                if (FailIssue)
                    return Task.FromResult(Json(HttpStatusCode.Forbidden, "{\"Error\":{\"Message\":\"nope\",\"Code\":\"StaffMemberNotFound\"}}"));
                Issued++;
                var expires = _clock.GetUtcNow().AddHours(24).ToString("o");
                return Task.FromResult(Json(HttpStatusCode.OK,
                    "{\"AccessToken\":\"issued-" + Issued + "\",\"TokenType\":\"Bearer\",\"Expires\":\"" + expires + "\"}"));
            }
            if (path.EndsWith("/usertoken/renew", StringComparison.OrdinalIgnoreCase))
            {
                if (FailRenew)
                    return Task.FromResult(Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"no\",\"Code\":\"X\"}}"));
                Renewed++;
                var expires = _clock.GetUtcNow().AddHours(24).ToString("o");
                return Task.FromResult(Json(HttpStatusCode.OK,
                    "{\"AccessToken\":\"renewed-" + Renewed + "\",\"Expires\":\"" + expires + "\"}"));
            }
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }
    }

    private sealed class FixedOptions : IOptionsMonitor<MindbodyOptions>
    {
        public MindbodyOptions CurrentValue { get; } = new() { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" };
        public MindbodyOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodyOptions, string?> listener) => null;
    }

    private static (StaffTokenProvider Provider, Handler Handler, FixedTimeProvider Clock) Create()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
        var handler = new Handler(clock);
        var client = new MindbodyPublicApiClient(new HttpClient(handler), new MindbodyPublicApiClientOptions { ApiKey = "k" });
        return (new StaffTokenProvider(client, new FixedOptions(), clock, NullLogger<StaffTokenProvider>.Instance), handler, clock);
    }

    [TestMethod]
    public async Task ReusesTheTokenWhileItIsFresh()
    {
        var (provider, handler, clock) = Create();

        var first = await provider.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromHours(10));
        var second = await provider.GetTokenAsync(default);

        Assert.AreEqual(first, second);
        Assert.AreEqual(1, handler.Issued);
        Assert.AreEqual(0, handler.Renewed);
    }

    [TestMethod]
    public async Task RenewsBeforeTheTokenLapses()
    {
        var (provider, handler, clock) = Create();
        await provider.GetTokenAsync(default);

        clock.Advance(TimeSpan.FromHours(23.5));
        var token = await provider.GetTokenAsync(default);

        Assert.AreEqual("renewed-1", token);
        Assert.AreEqual(1, handler.Issued);
    }

    [TestMethod]
    public async Task KeepsWorkingForWeeksByIssuingAgainWhenRenewalsRunOut()
    {
        var (provider, handler, clock) = Create();
        await provider.GetTokenAsync(default);

        for (var day = 0; day < 30; day++)
        {
            clock.Advance(TimeSpan.FromHours(23.5));
            var token = await provider.GetTokenAsync(default);
            Assert.IsFalse(string.IsNullOrEmpty(token));
        }

        Assert.IsTrue(handler.Issued > 1, "a fresh token must be issued once renewals run out");
    }

    [TestMethod]
    public async Task IssuesAgainWhenRenewalFails()
    {
        var (provider, handler, clock) = Create();
        await provider.GetTokenAsync(default);
        handler.FailRenew = true;

        clock.Advance(TimeSpan.FromHours(23.5));
        var token = await provider.GetTokenAsync(default);

        Assert.AreEqual("issued-2", token);
    }

    [TestMethod]
    public async Task ForgetsARejectedTokenOnce()
    {
        var (provider, handler, _) = Create();
        var token = await provider.GetTokenAsync(default);

        await provider.InvalidateAsync(token, default);
        await provider.InvalidateAsync(token, default);
        var next = await provider.GetTokenAsync(default);

        Assert.AreEqual("issued-2", next);
        Assert.AreEqual(2, handler.Issued);
    }

    [TestMethod]
    public async Task ConcurrentCallersShareOneIssue()
    {
        var (provider, handler, _) = Create();

        var tokens = await Task.WhenAll(
            provider.GetTokenAsync(default), provider.GetTokenAsync(default), provider.GetTokenAsync(default));

        Assert.AreEqual(1, handler.Issued);
        Assert.AreEqual(1, new HashSet<string>(tokens).Count);
    }

    [TestMethod]
    public async Task AFailedIssueDoesNotPoisonLaterCalls()
    {
        var (provider, handler, _) = Create();
        handler.FailIssue = true;
        await Assert.ThrowsExceptionAsync<StudioException>(() => provider.GetTokenAsync(default));

        handler.FailIssue = false;
        var token = await provider.GetTokenAsync(default);

        Assert.AreEqual("issued-1", token);
    }
}
