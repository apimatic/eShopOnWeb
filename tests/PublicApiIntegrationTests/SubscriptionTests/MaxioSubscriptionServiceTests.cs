using System;
using System.Collections.Generic;
using System.Linq;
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

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath));
            var (status, body) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static MaxioSubscriptionService Create(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, settings, new Turns(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static readonly SubscriptionCaller Caller = new("user-1", "jane.doe@example.com");

    private const string Plans = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";
    private const string Customer = """{"customer":{"id":11,"reference":"user-1","email":"jane.doe@example.com"}}""";
    private const string ProSub = """{"subscription":{"id":77,"state":"active","product_price_in_cents":29900,"product":{"id":1,"handle":"eshop-pro","name":"Pro"}}}""";

    [TestMethod]
    public async Task SubscribeReturnsExistingLiveSubscriptionWithoutWriting()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => (HttpStatusCode.OK, Plans),
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.EndsWith("customers/11/subscriptions.json") => (HttpStatusCode.OK, "[" + ProSub + "]"),
            var p when p.EndsWith("subscriptions/77.json") => (HttpStatusCode.OK, ProSub),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });

        var sub = await Create(stub).SubscribeAsync(Caller, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(77, sub.Id);
        Assert.AreEqual("eshop-pro", sub.PlanHandle);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post), "a repeat must not write");
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        var stub = new Stub(r => (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Create(stub).SubscribeAsync(Caller, "not-offered", Guid.NewGuid(), CancellationToken.None));
        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task CancelOfSomeoneElsesSubscriptionIsNotFound()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, Customer),
            var p when p.EndsWith("customers/11/subscriptions.json") => (HttpStatusCode.OK, "[" + ProSub + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Create(stub).CancelAsync(Caller, 999, Guid.NewGuid(), CancellationToken.None));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post || c.Method == HttpMethod.Put || c.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task ProviderServerErrorOnReadIsABadGatewayNotAnEmptyList()
    {
        var stub = new Stub(r => (HttpStatusCode.InternalServerError, "{}"));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Create(stub).GetPlansAsync(CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
    }
}
