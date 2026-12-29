using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static SubscriptionService Build(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        return new SubscriptionService(client,
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<SubscriptionService>.Instance);
    }

    private const string Products = """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}}]""";
    private const string Customer = """{"customer":{"id":11,"reference":"u1"}}""";
    private const string HeldSub = """{"subscription":{"id":5,"state":"active","product_price_in_cents":29900,"product":{"handle":"eshop-pro","name":"Pro"}}}""";
    private static readonly SubscriptionCaller Caller = new("u1", "user", "u1@example.com");

    [TestMethod]
    public async Task Subscribe_WhenAlreadyHeld_ReturnsExistingWithoutWriting()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Products),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/11/subscriptions") => Json(HttpStatusCode.OK, "[" + HeldSub + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}")
        });

        var dto = await Build(stub).SubscribeAsync(Caller, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(5, dto.Id);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post), "no write must go out");
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var stub = new Stub(r => Json(HttpStatusCode.OK, r.RequestUri!.AbsolutePath.Contains("/product_families/") ? Products : "{}"));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(stub).SubscribeAsync(Caller, "not-offered", CancellationToken.None));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_WriteAnswering503_IsSentOnce()
    {
        var stub = new Stub(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Post) return Json(HttpStatusCode.ServiceUnavailable, "{}");
            if (p.Contains("/product_families/")) return Json(HttpStatusCode.OK, Products);
            if (p.Contains("customers/lookup")) return Json(HttpStatusCode.OK, Customer);
            return Json(HttpStatusCode.OK, "[]");
        });

        await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(stub).SubscribeAsync(Caller, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(1, stub.Calls.Count(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Cancel_OfSomeoneElsesSubscription_Is404()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/11/subscriptions") => Json(HttpStatusCode.OK, "[" + HeldSub + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}")
        });

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(stub).CancelAsync(Caller, 999, CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method != HttpMethod.Get));
    }
}
