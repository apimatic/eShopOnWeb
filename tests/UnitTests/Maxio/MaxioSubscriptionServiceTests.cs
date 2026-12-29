using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, json) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private const string Plans = """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"u1","email":"a@b.c"}}""";
    private const string LiveSub = """[{"subscription":{"id":42,"state":"active","product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900},"product_price_in_cents":29900}}]""";

    private static (MaxioSubscriptionService, Stub) Build(Func<HttpRequestMessage, (HttpStatusCode, string)> responder)
    {
        var stub = new Stub(responder);
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" };
        return (new MaxioSubscriptionService(client, settings, new StripedLocks(), NullLogger<MaxioSubscriptionService>.Instance), stub);
    }

    private static (HttpStatusCode, string) Route(HttpRequestMessage r)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.Contains("/products")) return (HttpStatusCode.OK, Plans);
        if (path.Contains("customers/lookup")) return (HttpStatusCode.OK, Customer);
        if (path.Contains("/subscriptions")) return (HttpStatusCode.OK, LiveSub);
        return (HttpStatusCode.NotFound, "{}");
    }

    private static readonly SubscriptionUser User = new("u1", "a@b.c");

    [Fact]
    public async Task Subscribe_UnofferedPlan_IsRejectedBeforeAnyWrite()
    {
        var (svc, stub) = Build(Route);
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SubscribeAsync(User, "not-offered", CancellationToken.None));
        Assert.Equal(SubscriptionFailureKind.InvalidRequest, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Subscribe_WhenLiveSubscriptionOnPlanExists_ReturnsItWithoutWriting()
    {
        var (svc, stub) = Build(Route);
        var info = await svc.SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        Assert.Equal(42, info.SubscriptionId);
        Assert.True(info.IsActive);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Cancel_SubscriptionOfSomeoneElse_IsNotFoundWithoutWriting()
    {
        var (svc, stub) = Build(Route);
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.CancelAsync(User, 999, CancellationToken.None));
        Assert.Equal(SubscriptionFailureKind.NotFound, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST") || c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task ProviderAuthFailure_IsReportedAsUnavailable_NotAsCallerError()
    {
        var (svc, _) = Build(_ => (HttpStatusCode.Unauthorized, "{}"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.ListPlansAsync(CancellationToken.None));
        Assert.Equal(SubscriptionFailureKind.Unavailable, ex.Kind);
    }

    [Theory]
    [InlineData(null, "s", "f")]
    [InlineData("k", "", "f")]
    [InlineData("k", "s", " ")]
    public void Settings_MissingRequiredKey_FailsValidation(string? key, string sub, string family)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = key, ["Maxio:Subdomain"] = sub, ["Maxio:ProductFamilyHandle"] = family,
        }).Build();
        Assert.Throws<InvalidOperationException>(() => MaxioSettings.Load(cfg).Validate());
    }

    [Fact]
    public void Settings_BaseUrlOverride_ReplacesSubdomainRequirement()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "k", ["Maxio:ProductFamilyHandle"] = "f", ["Maxio:BaseUrl"] = "http://localhost:1234",
        }).Build();
        MaxioSettings.Load(cfg).Validate();
    }
}
