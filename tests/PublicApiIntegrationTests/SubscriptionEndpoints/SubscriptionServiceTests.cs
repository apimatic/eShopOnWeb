using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Calls { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private const string ProductsJson = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private const string SubscriptionJson = """{"subscription":{"id":42,"state":"active","reference":"u@x.io:eshop-pro"}}""";

    private static (SubscriptionService Service, CatalogContext Db) Create(StubHandler handler, string dbName)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 0 },
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new SubscriptionService(client, db, settings, NullLogger<SubscriptionService>.Instance), db);
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRefusedBeforeAnyWrite()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, ProductsJson));
        var (service, _) = Create(handler, nameof(UnknownPlanHandleIsRefusedBeforeAnyWrite));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync("u@x.io", "not-offered", null, null, default));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.Status);
        Assert.IsFalse(handler.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task SecondSubscribeForSamePlanDoesNotCreateAgain()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, ProductsJson),
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.NotFound, "{}"),
            var p when p.EndsWith("/customers.json") => Json(HttpStatusCode.Created, """{"customer":{"id":7}}"""),
            var p when p.EndsWith("/subscriptions.json") => Json(HttpStatusCode.Created, SubscriptionJson),
            var p when p.Contains("/subscriptions/lookup") => Json(HttpStatusCode.OK, SubscriptionJson),
            _ => Json(HttpStatusCode.NotFound, "{}"),
        });
        var (service, _) = Create(handler, nameof(SecondSubscribeForSamePlanDoesNotCreateAgain));

        var first = await service.SubscribeAsync("u@x.io", "eshop-pro", null, null, default);
        var second = await service.SubscribeAsync("u@x.io", "eshop-pro", null, null, default);

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(1, handler.Calls.FindAll(c => c.StartsWith("POST") && c.EndsWith("/subscriptions.json")).Count);
        Assert.AreEqual(1, handler.Calls.FindAll(c => c.StartsWith("POST") && c.EndsWith("/customers.json")).Count);
    }

    [TestMethod]
    public async Task ConnectionFailureOnCreateSubscriptionIsSettledByReReading()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/product_families/")) return Json(HttpStatusCode.OK, ProductsJson);
            if (p.Contains("/customers/lookup")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.EndsWith("/subscriptions.json")) throw new HttpRequestException("connection reset");
            if (p.Contains("/subscriptions/lookup")) return Json(HttpStatusCode.OK, SubscriptionJson); // it did land
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var (service, _) = Create(handler, nameof(ConnectionFailureOnCreateSubscriptionIsSettledByReReading));

        var result = await service.SubscribeAsync("u@x.io", "eshop-pro", null, null, default);

        Assert.AreEqual(42, result.Subscription.Id);
        Assert.AreEqual(1, handler.Calls.FindAll(c => c.StartsWith("POST")).Count); // never resent
    }

    [TestMethod]
    public async Task ConnectionFailureWhenWriteDidNotLandReleasesTheClaim()
    {
        var handler = new StubHandler(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("/product_families/")) return Json(HttpStatusCode.OK, ProductsJson);
            if (p.Contains("/customers/lookup")) return Json(HttpStatusCode.OK, """{"customer":{"id":7}}""");
            if (p.EndsWith("/subscriptions.json")) throw new HttpRequestException("connection reset");
            return Json(HttpStatusCode.NotFound, "{}"); // lookup: not found
        });
        var (service, db) = Create(handler, nameof(ConnectionFailureWhenWriteDidNotLandReleasesTheClaim));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync("u@x.io", "eshop-pro", null, null, default));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.Status);
        Assert.AreEqual(0, await db.MaxioSubscriptionClaims.CountAsync());
    }
}
