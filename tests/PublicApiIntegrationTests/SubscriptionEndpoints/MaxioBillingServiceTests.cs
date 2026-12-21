using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingServiceTests
{
    private const string ProductsJson =
        """[{"product":{"id":1,"handle":"plan-one","name":"Plan One","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}}]""";

    private const string SubscriptionJson =
        """{"subscription":{"id":20,"reference":"eshop-subscription:user-1:plan-one","state":"active","product":{"id":1,"handle":"plan-one","name":"Plan One"},"product_price_in_cents":29900,"current_period_ends_at":"2027-01-21T06:22:04Z","customer":{"id":10}}}""";

    [TestMethod]
    public async Task ListsPlansFromTheConfiguredFamily()
    {
        var handler = new StubHandler(req => Json(HttpStatusCode.OK, ProductsJson));
        var service = CreateService(handler);

        var plans = await service.ListPlansAsync(CancellationToken.None);

        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("plan-one", plans[0].Handle);
        Assert.AreEqual(29900L, plans[0].PriceInCents);
        StringAssert.Contains(handler.Paths.Single(p => p.Contains("/product_families/")), "test-family");
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/products")) return Json(HttpStatusCode.OK, ProductsJson);
            if (path.Contains("customers/lookup")) return NotFound();
            if (path.Contains("/subscriptions/lookup")) return NotFound();
            if (path.Contains("/subscriptions")) return Json(HttpStatusCode.OK, SubscriptionJson);
            if (path.Contains("/customers")) return Json(HttpStatusCode.OK, CustomerJson());
            return NotFound();
        });
        var service = CreateService(handler);

        var first = await service.SubscribeAsync("user-1", "plan-one", "shopper@example.com", CancellationToken.None);
        var second = await service.SubscribeAsync("user-1", "plan-one", "shopper@example.com", CancellationToken.None);

        Assert.AreEqual(20, first.SubscriptionId);
        Assert.AreEqual("active", first.State);
        Assert.AreEqual(29900L, first.PriceInCents);
        Assert.IsTrue(first.NextBillingAt.HasValue);
        Assert.AreEqual(first.Reference, second.Reference);
        Assert.AreEqual(1, handler.CountOf(HttpMethod.Post, "/subscriptions"));
        Assert.AreEqual(1, handler.CountOf(HttpMethod.Post, "/customers"));
    }

    [TestMethod]
    public async Task UnknownCustomerWriteIsReconciledBeforeReporting()
    {
        var customerReads = 0;
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/products")) return Json(HttpStatusCode.OK, ProductsJson);
            if (path.Contains("customers/lookup"))
            {
                // first lookup: not found; second lookup: the create did land.
                return ++customerReads == 1 ? NotFound() : Json(HttpStatusCode.OK, CustomerJson());
            }
            if (path.Contains("/customers") && req.Method == HttpMethod.Post)
                throw new HttpRequestException("connection reset");
            if (path.Contains("subscriptions/lookup")) return NotFound();
            if (path.Contains("/subscriptions")) return Json(HttpStatusCode.OK, SubscriptionJson);
            return NotFound();
        });
        var service = CreateService(handler);

        var result = await service.SubscribeAsync("user-1", "plan-one", "shopper@example.com", CancellationToken.None);

        Assert.AreEqual(20, result.SubscriptionId);
        Assert.AreEqual(2, customerReads);
        Assert.AreEqual(1, handler.CountOf(HttpMethod.Post, "/customers"));
    }

    [TestMethod]
    public async Task UnknownSubscriptionWriteIsReconciledByReference()
    {
        var lookups = 0;
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/products")) return Json(HttpStatusCode.OK, ProductsJson);
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, CustomerJson());
            if (path.Contains("/subscriptions/lookup"))
                return ++lookups == 1 ? NotFound() : Json(HttpStatusCode.OK, SubscriptionJson);
            if (path.Contains("/subscriptions") && req.Method == HttpMethod.Post)
                throw new HttpRequestException("connection reset");
            return NotFound();
        });
        var service = CreateService(handler);

        var result = await service.SubscribeAsync("user-1", "plan-one", "shopper@example.com", CancellationToken.None);

        Assert.AreEqual(20, result.SubscriptionId);
        Assert.AreEqual(2, lookups);
        Assert.AreEqual(1, handler.CountOf(HttpMethod.Post, "/subscriptions"));
    }

    [TestMethod]
    public async Task RejectedSubscriptionReleasesTheClaim()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/products")) return Json(HttpStatusCode.OK, ProductsJson);
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, CustomerJson());
            if (path.Contains("/subscriptions") && req.Method == HttpMethod.Post)
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");
            return NotFound();
        });
        var service = CreateService(handler);

        var failure = await Assert.ThrowsExceptionAsync<MaxioBillingException>(
            () => service.SubscribeAsync("user-1", "plan-one", "shopper@example.com", CancellationToken.None));

        Assert.AreEqual(422, failure.StatusCode);
        StringAssert.Contains(failure.Message, "No payment method was on file");

        // The claim was released, so a later attempt is allowed to reach Maxio again.
        await Assert.ThrowsExceptionAsync<MaxioBillingException>(
            () => service.SubscribeAsync("user-1", "plan-one", "shopper@example.com", CancellationToken.None));
        Assert.AreEqual(2, handler.CountOf(HttpMethod.Post, "/subscriptions"));
    }

    [TestMethod]
    public async Task PlanOutsideTheLiveCatalogIsRejectedBeforeAnyWrite()
    {
        var handler = new StubHandler(req => Json(HttpStatusCode.OK, ProductsJson));
        var service = CreateService(handler);

        var failure = await Assert.ThrowsExceptionAsync<MaxioBillingException>(
            () => service.SubscribeAsync("user-1", "not-a-plan", "shopper@example.com", CancellationToken.None));

        Assert.AreEqual(400, failure.StatusCode);
        Assert.AreEqual(0, handler.CountOf(HttpMethod.Post, "/customers"));
        Assert.AreEqual(0, handler.CountOf(HttpMethod.Post, "/subscriptions"));
    }

    private static string CustomerJson() =>
        """{"customer":{"id":10,"email":"shopper@example.com","reference":"eshop-customer:user-1","first_name":"shopper","last_name":"Subscriber"}}""";

    private static MaxioBillingService CreateService(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled()
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };
        return new MaxioBillingService(client, db, settings, NullLogger<MaxioBillingService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage NotFound() =>
        Json(HttpStatusCode.NotFound, """{"errors":["not found"]}""");

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<string> Paths { get; } = new();

        public List<(HttpMethod Method, string Path)> Calls { get; } = new();

        public List<string?> Bodies { get; } = new();

        public int CountOf(HttpMethod method, string pathPart) =>
            Calls.Count(c => c.Method == method && c.Path.Contains(pathPart));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            Calls.Add((request.Method, path));
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult());
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
