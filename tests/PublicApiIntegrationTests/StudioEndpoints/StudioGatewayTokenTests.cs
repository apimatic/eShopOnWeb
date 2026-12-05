using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioGatewayTokenTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Settings : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new() { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Authorization)> Calls { get; } = new();
        public HttpStatusCode? RejectNextAuthorized;
        private int _issued;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var auth = request.Headers.TryGetValues("authorization", out var v) ? v.First() : null;
            Calls.Add((request.Method, path, auth));
            string json;
            if (path.EndsWith("/usertoken/issue"))
            {
                _issued++;
                json = "{\"TokenType\":\"Bearer\",\"AccessToken\":\"token-" + _issued + "\",\"Expires\":\"2026-12-06T08:00:00Z\",\"User\":{\"Id\":1,\"Type\":\"Staff\"}}";
            }
            else if (RejectNextAuthorized is { } status && auth == "token-1")
            {
                RejectNextAuthorized = null;
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent("{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}", System.Text.Encoding.UTF8, "application/json"),
                    RequestMessage = request,
                });
            }
            else
            {
                json = "{\"PaginationResponse\":{\"PageSize\":1,\"TotalResults\":1},\"StaffMembers\":[{\"Id\":1}]}";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static (StudioGateway Gateway, Stub Stub, Clock Clock) Build()
    {
        var stub = new Stub();
        var clock = new Clock();
        var client = new MindbodyPublicApiClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, new MindbodyPublicApiClientOptions { ApiKey = "k" });
        var gateway = new StudioGateway(client, new Settings(), new MemoryCache(new MemoryCacheOptions()), clock, NullLogger<StudioGateway>.Instance);
        return (gateway, stub, clock);
    }

    [TestMethod]
    public async Task The_staff_token_is_cached_then_renewed_before_it_expires_when_the_app_runs_for_days()
    {
        var (gateway, stub, clock) = Build();

        await gateway.GetStaffAsync(CancellationToken.None);
        await gateway.GetStaffAsync(CancellationToken.None);
        Assert.AreEqual(1, stub.Calls.Count(c => c.Path.EndsWith("/usertoken/issue")));

        // 5 minutes before the token's expiry the next call already uses a fresh token
        clock.Now = new DateTimeOffset(2026, 12, 6, 7, 55, 0, TimeSpan.Zero);
        await gateway.GetStaffAsync(CancellationToken.None);
        Assert.AreEqual(2, stub.Calls.Count(c => c.Path.EndsWith("/usertoken/issue")));
        Assert.AreEqual("token-2", stub.Calls.Last().Authorization);
    }

    [TestMethod]
    public async Task A_token_the_studio_rejects_is_replaced_once_and_the_call_repeated()
    {
        var (gateway, stub, _) = Build();
        await gateway.GetStaffAsync(CancellationToken.None);
        stub.RejectNextAuthorized = HttpStatusCode.Unauthorized;

        await gateway.GetStaffAsync(CancellationToken.None);

        Assert.AreEqual(2, stub.Calls.Count(c => c.Path.EndsWith("/usertoken/issue")));
        Assert.AreEqual("token-2", stub.Calls.Last().Authorization);
    }

    [TestMethod]
    public void Missing_or_blank_credentials_stop_the_host_from_starting()
    {
        var blank = new MindbodySettings { ApiKey = "k", SiteId = "-99", Username = " ", Password = "p" };
        var ex = Assert.ThrowsException<InvalidOperationException>(blank.Validate);
        StringAssert.Contains(ex.Message, "Mindbody:Username");
        Assert.IsFalse(ex.Message.Contains("Mindbody:ApiKey"));
    }

    [TestMethod]
    public void Times_come_out_with_the_site_offset_across_daylight_saving()
    {
        var clock = new SiteClock(TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"), TimeProvider.System);
        Assert.AreEqual("2026-12-06T07:00:00-08:00", clock.Iso(new DateTime(2026, 12, 6, 7, 0, 0)));
        Assert.AreEqual("2026-07-06T07:00:00-07:00", clock.Iso(new DateTime(2026, 7, 6, 7, 0, 0)));
        // an offset-less studio time keeps its wall clock whatever offset the SDK attached to it
        Assert.AreEqual("2026-12-06T07:00:00-08:00", clock.IsoOfOffsetless(new DateTimeOffset(2026, 12, 6, 7, 0, 0, TimeSpan.FromHours(5))));
    }
}
