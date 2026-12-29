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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var r = _responder(request);
            r.RequestMessage = request;
            return Task.FromResult(r);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService Create(Stub stub)
    {
        var options = new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" };
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
        });
        return new MaxioSubscriptionService(client, Options.Create(options), new StripedLocks(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static readonly SubscriberIdentity Me = new("user-1", "me@example.com", "me@example.com");
    private const string OnePlan = """[{"product":{"id":1,"handle":"plan-a","name":"A","price_in_cents":100,"interval":1,"interval_unit":"month"}}]""";

    [Fact]
    public async Task Subscribe_UnofferedPlan_NeverWrites()
    {
        var stub = new Stub(_ => Json(HttpStatusCode.OK, OnePlan));
        var svc = Create(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SubscribeAsync(Me, "other", default));

        Assert.Equal(SubscriptionFailure.PlanNotOffered, ex.Failure);
        Assert.DoesNotContain(stub.Requests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Subscribe_ProviderErrorOnWrite_IsSentOnceAndStands()
    {
        var stub = new Stub(r =>
        {
            if (r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("product_families")) return Json(HttpStatusCode.OK, OnePlan);
            if (r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("read_by_reference") || r.RequestUri!.AbsolutePath.Contains("lookup"))
                return Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"user-1"}}""");
            if (r.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, "[]");
            return Json(HttpStatusCode.ServiceUnavailable, "{}");
        });
        var svc = Create(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SubscribeAsync(Me, "plan-a", default));

        Assert.Equal(SubscriptionFailure.ProviderUnavailable, ex.Failure);
        Assert.Equal(1, stub.Requests.FindAll(r => r.Method == HttpMethod.Post).Count);
    }

    [Fact]
    public void Options_BlankRequiredValue_FailsFast()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new MaxioOptions { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }.Validate());
        Assert.Contains("Maxio:ApiKey", ex.Message);
    }

    [Fact]
    public void Options_BaseUrlMustBeAbsolute()
    {
        Assert.Throws<InvalidOperationException>(() => new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }.Validate());
    }
}
