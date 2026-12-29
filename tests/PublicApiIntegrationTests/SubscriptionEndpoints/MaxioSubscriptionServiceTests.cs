using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var (status, json) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private const string Plans = """[{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"user@example.com","email":"user@example.com","first_name":"user","last_name":"x"}}""";
    private const string ActiveBasic = """{"subscription":{"id":5,"state":"active","product":{"id":2,"handle":"basic","name":"Basic","price_in_cents":2900}}}""";

    private static MaxioSubscriptionService Create(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Retry = RetryOptions.Disabled(),
            });
        var settings = Options.Create(new MaxioSettings { ApiKey = "test", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, settings, new Turns(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static (HttpStatusCode, string) Route(HttpRequestMessage r, string subscriptions, (HttpStatusCode, string)? createSubscription = null)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.Contains("/product_families/") && path.EndsWith("/products.json")) return (HttpStatusCode.OK, Plans);
        if (path.EndsWith("/customers/lookup.json")) return (HttpStatusCode.OK, Customer);
        if (path.Contains("/customers/7/subscriptions")) return (HttpStatusCode.OK, subscriptions);
        if (r.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            return createSubscription ?? (HttpStatusCode.Created, ActiveBasic);
        return (HttpStatusCode.NotFound, "{}");
    }

    [TestMethod]
    public async Task UnknownPlanIsRefusedBeforeAnyWrite()
    {
        var handler = new StubHandler(r => Route(r, "[]"));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Create(handler).SubscribeAsync("user@example.com", "not-a-plan", CancellationToken.None));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(q => q.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task SubscribingTwiceToTheSamePlanIsARepeat()
    {
        var handler = new StubHandler(r => Route(r, "[" + ActiveBasic + "]"));
        var (sub, created) = await Create(handler).SubscribeAsync("User@Example.com", "basic", CancellationToken.None);

        Assert.IsFalse(created);
        Assert.AreEqual(5, sub.Id);
        Assert.IsFalse(handler.Requests.Any(q => q.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task AWriteThatFailsWith503IsSentOnce()
    {
        var handler = new StubHandler(r => Route(r, "[]", (HttpStatusCode.ServiceUnavailable, "{}")));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Create(handler).SubscribeAsync("user@example.com", "basic", CancellationToken.None));

        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(q => q.Method == HttpMethod.Post && q.Path.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task SwitchOnSubscriptionTheCallerDoesNotOwnIsNotFound()
    {
        var handler = new StubHandler(r => Route(r, "[" + ActiveBasic + "]"));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Create(handler).SwitchPlanAsync("user@example.com", 999, "pro", CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(q => q.Method == HttpMethod.Post));
    }
}
