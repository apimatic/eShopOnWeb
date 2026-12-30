using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<string> Calls { get; } = new();
        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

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

    private static SubscriptionService NewService(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new SubscriptionService(client, settings, NullLogger<SubscriptionService>.Instance);
    }

    private const string PlansJson = """[{"product":{"id":1,"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";

    [TestMethod]
    public void SettingsRequireKeyFamilyAndSiteOrBaseUrl()
    {
        Assert.AreEqual(3, new MaxioSettings().Validate().Count);
        Assert.AreEqual(0, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:9" }.Validate().Count);
        Assert.AreEqual(1, new MaxioSettings { ApiKey = " ", ProductFamilyHandle = "f", Subdomain = "s" }.Validate().Count);
    }

    [TestMethod]
    public async Task ListPlansReturnsOfferedPlansOnly()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, PlansJson));
        var plans = await NewService(handler).ListPlansAsync(CancellationToken.None);
        Assert.AreEqual(1, plans.Plans.Count);
        Assert.AreEqual("basic-plan", plans.Plans[0].Handle);
        Assert.IsFalse(plans.Truncated);
    }

    [TestMethod]
    public async Task SubscribeToUnofferedPlanIsRejectedWithoutAnyWrite()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, PlansJson));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            NewService(handler).SubscribeAsync(new Subscriber("u", "u@x.com"), "other-family-plan", CancellationToken.None));
        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(handler.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task CancelOfSomeoneElsesSubscriptionIs404AndNeverWrites()
    {
        // caller has no Maxio customer at all
        var handler = new StubHandler(_ => (HttpStatusCode.NotFound, "{}"));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            NewService(handler).CancelAsync(new Subscriber("u", "u@x.com"), 42, CancellationToken.None));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(handler.Calls.Exists(c => c.StartsWith("DELETE") || c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task ProviderServerErrorOnReadIsABadGateway()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.Unauthorized, "{}"));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            NewService(handler).ListPlansAsync(CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode); // our credentials are not the caller's fault
    }
}
