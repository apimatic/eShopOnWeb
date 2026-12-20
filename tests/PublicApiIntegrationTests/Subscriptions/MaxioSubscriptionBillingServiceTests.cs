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
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private const string User = "shopper@example.com";

    [TestMethod]
    public async Task ListPlans_ReturnsActiveProductsFromConfiguredFamily()
    {
        var handler = new StubHandler((request, _) => Json(HttpStatusCode.OK, ProductFamilyJson));
        var service = CreateService(handler);

        var result = await service.ListPlansAsync(CancellationToken.None);

        Assert.AreEqual(2, result.Plans.Count);
        Assert.AreEqual("pro-plan", result.Plans[0].Handle);
        Assert.AreEqual(29900L, result.Plans[0].PriceInCents);
        Assert.IsFalse(result.Truncated);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/product_families/")));
        StringAssert.Contains(handler.Requests[0].RequestUri!.AbsolutePath, "handle%3Atest-family");
    }

    [TestMethod]
    public async Task Subscribe_CreatesCustomerAndSubscription_ThenReplaysTheCompletedClaim()
    {
        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, ProductFamilyJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/products/handle/"))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, "{}");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.Created, CustomerJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/777.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var databaseName = Guid.NewGuid().ToString("N");
        var service = CreateService(handler, databaseName);

        var first = await service.SubscribeAsync(User, User, "pro-plan", CancellationToken.None);
        Assert.AreEqual(777, first.Subscription.Id);
        Assert.AreEqual("pro-plan", first.Subscription.PlanHandle);
        Assert.AreEqual(29900L, first.Subscription.PriceInCents);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.IsNotNull(first.Subscription.NextBillingDate);
        Assert.IsFalse(first.AlreadySubscribed);

        var createSubscriptionBodies = handler.Bodies
            .Where((b, i) => handler.Requests[i].Method == HttpMethod.Post &&
                             handler.Requests[i].RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            .ToList();
        Assert.AreEqual(1, createSubscriptionBodies.Count);
        StringAssert.Contains(createSubscriptionBodies[0]!, "\"reference\":\"shopper@example.com:pro-plan\"");
        StringAssert.Contains(createSubscriptionBodies[0]!, "\"customer_id\":55");

        // Simulate a fresh request after the local mirror was lost (in-memory restart):
        // the completed claim must replay the earlier result instead of writing again.
        service = CreateService(handler, databaseName);
        var replay = await service.SubscribeAsync(User, User, "pro-plan", CancellationToken.None);
        Assert.IsTrue(replay.AlreadySubscribed);
        Assert.AreEqual(777, replay.Subscription.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post &&
            r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task Subscribe_AllowsASecondPlanForTheSameUser()
    {
        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, ProductFamilyJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/products/handle/"))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.Created, CustomerJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.Created, body!.Contains("basic-plan")
                    ? BasicSubscriptionJson
                    : SubscriptionJson);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/777.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/778.json"))
            {
                return Json(HttpStatusCode.OK, BasicSubscriptionJson);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var service = CreateService(handler);

        var pro = await service.SubscribeAsync(User, User, "pro-plan", CancellationToken.None);
        var basic = await service.SubscribeAsync(User, User, "basic-plan", CancellationToken.None);

        Assert.AreEqual(777, pro.Subscription.Id);
        Assert.AreEqual(778, basic.Subscription.Id);
        Assert.AreEqual("basic-plan", basic.Subscription.PlanHandle);
        Assert.AreEqual(2, handler.Requests.Count(r => r.Method == HttpMethod.Post &&
            r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task Subscribe_RejectsAPlanOutsideTheConfiguredFamily()
    {
        var handler = new StubHandler((request, _) => Json(HttpStatusCode.OK, ProductFamilyJson));
        var service = CreateService(handler);

        var exception = await Assert.ThrowsExceptionAsync<BillingProviderException>(
            () => service.SubscribeAsync(User, User, "not-in-family", CancellationToken.None));

        Assert.AreEqual(400, exception.StatusCode);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task AmbiguousSubscriptionWrite_SettledByReferenceLookup()
    {
        var createAttempts = 0;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, ProductFamilyJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/products/handle/"))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                createAttempts++;
                throw new HttpRequestException("connection reset after the provider accepted the write");
            }
            if (request.Method == HttpMethod.Get && path.Contains("/subscriptions/lookup.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/777.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var service = CreateService(handler);

        var result = await service.SubscribeAsync(User, User, "pro-plan", CancellationToken.None);

        Assert.AreEqual(777, result.Subscription.Id);
        Assert.AreEqual(1, createAttempts);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json")));
    }

    [TestMethod]
    public async Task AmbiguousCustomerWrite_SettledByReferenceLookup()
    {
        var customerLookups = 0;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, ProductFamilyJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/products/handle/"))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return Json(++customerLookups == 1 ? HttpStatusCode.NotFound : HttpStatusCode.OK, CustomerJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset after the provider accepted the write");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/777.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var service = CreateService(handler);

        var result = await service.SubscribeAsync(User, User, "pro-plan", CancellationToken.None);

        Assert.AreEqual(777, result.Subscription.Id);
        Assert.AreEqual(2, customerLookups);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsEmptyWhenNoCustomerExists()
    {
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.NotFound, "{}"));
        var service = CreateService(handler);

        var result = await service.ListMySubscriptionsAsync(User, CancellationToken.None);

        Assert.AreEqual(0, result.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ClaimStore_RejectsDuplicatePrimaryKey_EvenWithInMemoryProvider()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var db = CreateDatabase(databaseName);
        db.SubscriptionClaims.Add(new Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate
            .SubscriptionClaim("duplicate-key", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        db = CreateDatabase(databaseName);
        db.SubscriptionClaims.Add(new Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate
            .SubscriptionClaim("duplicate-key", DateTimeOffset.UtcNow));

        // EF InMemory raises ArgumentException; SQL Server raises DbUpdateException.
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => db.SaveChangesAsync());
    }

    private static MaxioSubscriptionBillingService CreateService(StubHandler handler, string? databaseName = null)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Environment = ServerEnvironment.Us
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        options.Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test",
            ProductFamilyHandle = "test-family"
        };
        return new MaxioSubscriptionBillingService(
            client, CreateDatabase(databaseName), settings, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static CatalogContext CreateDatabase(string? databaseName)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString("N"))
            .Options;
        return new CatalogContext(options);
    }

    private const string ProductFamilyJson = """
        [
          {"product":{"id":7126957,"handle":"pro-plan","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
          {"product":{"id":7126958,"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}
        ]
        """;

    private const string ProductJson = """
        {"product":{"id":7126957,"handle":"pro-plan","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}
        """;

    private const string CustomerJson = """
        {"customer":{"id":55,"email":"shopper@example.com","reference":"shopper@example.com"}}
        """;

    private const string SubscriptionJson = """
        {"subscription":{"id":777,"reference":"shopper@example.com:pro-plan","state":"active",
          "product_price_in_cents":29900,"current_period_ends_at":"2026-12-28T00:00:00Z",
          "next_assessment_at":"2026-12-28T00:00:00Z",
          "product":{"handle":"pro-plan","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
        """;

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            Requests.Add(request);
            Bodies.Add(body);
            var response = _responder(request, body);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private const string BasicSubscriptionJson = """
        {"subscription":{"id":778,"reference":"shopper@example.com:basic-plan","state":"active",
          "product_price_in_cents":2900,"current_period_ends_at":"2026-12-28T00:00:00Z",
          "next_assessment_at":"2026-12-28T00:00:00Z",
          "product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}}
        """;

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
