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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private const string UserId = "user-1";
    private const string Email = "user-1@example.com";
    private const string CustomerReference = UserId;
    private const string SubscriptionReference = "eshop-sub-user-1";

    private const string ProductsJson = """
        [
          {
            "product": {
              "id": 11,
              "name": "Pro Plan",
              "handle": "eshop-pro",
              "price_in_cents": 29900,
              "interval": 1,
              "interval_unit": "month"
            }
          }
        ]
        """;

    private const string CustomerJson = """
        {
          "customer": {
            "id": 100,
            "reference": "user-1",
            "email": "user-1@example.com"
          }
        }
        """;

    private const string SubscriptionJson = """
        {
          "subscription": {
            "id": 500,
            "state": "active",
            "product_price_in_cents": 29900,
            "next_assessment_at": "2027-01-17T14:44:17+05:00",
            "current_period_ends_at": "2027-01-17T14:44:17+05:00",
            "reference": "eshop-sub-user-1",
            "customer": { "id": 100 },
            "product": { "handle": "eshop-pro", "name": "Pro Plan" }
          }
        }
        """;

    [TestMethod]
    public async Task Subscribe_DoubleClick_CreatesCustomerAndSubscriptionOnce()
    {
        var customerExists = false;
        var subscriptionExists = false;
        var customerCreates = 0;
        var subscriptionCreates = 0;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return customerExists ? Json(HttpStatusCode.OK, CustomerJson) : Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                customerCreates++;
                customerExists = true;
                return Json(HttpStatusCode.Created, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                return subscriptionExists ? Json(HttpStatusCode.OK, SubscriptionJson) : Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                subscriptionCreates++;
                subscriptionExists = true;
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            return Json(HttpStatusCode.NotFound, "{}");
        });

        var databaseName = Guid.NewGuid().ToString();
        var (firstService, _) = CreateService(handler, databaseName);
        var (secondService, _) = CreateService(handler, databaseName);

        var first = await firstService.SubscribeAsync(UserId, Email, "eshop-pro");
        var second = await secondService.SubscribeAsync(UserId, Email, "eshop-pro");
        var db = CreateDb(databaseName);

        Assert.IsTrue(first.WasCreated);
        Assert.IsFalse(second.WasCreated);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, customerCreates);
        Assert.AreEqual(1, subscriptionCreates);

        var customerClaim = await db.MaxioCustomerClaims.SingleAsync(c => c.UserId == UserId);
        var subscriptionClaim = await db.MaxioSubscriptionClaims.SingleAsync(c => c.UserId == UserId);
        Assert.AreEqual(100, customerClaim.MaxioCustomerId);
        Assert.AreEqual(500, subscriptionClaim.MaxioSubscriptionId);
        Assert.AreEqual(CustomerReference, customerClaim.Reference);
        Assert.AreEqual(SubscriptionReference, subscriptionClaim.Reference);

        var subscriptionRequest = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json");
        var subscriptionBody = handler.Bodies[handler.Requests.IndexOf(subscriptionRequest)];
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"customer_id\":100");
        StringAssert.Contains(subscriptionBody, $"\"reference\":\"{SubscriptionReference}\"");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task Subscribe_RejectsUnknownPlanBeforeCallingMaxioWrites()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            return Json(HttpStatusCode.OK, "{}");
        });

        var (service, _) = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<MaxioSubscriptionBillingException>(
            () => service.SubscribeAsync(UserId, Email, "unknown-plan"));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual("unknown_plan", ex.ErrorCode);
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.IsFalse(handler.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ListPlans_ReportsTruncatedWhenPageCapIsHit()
    {
        var products = string.Join(",", Enumerable.Range(1, 200).Select(i =>
            "{\"product\":{\"id\":" + i + ",\"name\":\"Plan " + i + "\",\"handle\":\"plan-" + i + "\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}"));
        var pageJson = $"[{products}]";
        var requests = 0;

        var handler = new StubHandler(request =>
        {
            requests++;
            return Json(HttpStatusCode.OK, pageJson);
        });

        var (service, _) = CreateService(handler);

        var catalog = await service.ListPlansAsync();

        Assert.IsTrue(catalog.IsTruncated);
        Assert.AreEqual(25, requests);
        Assert.AreEqual(25 * 200, catalog.Plans.Count);
    }

    [TestMethod]
    public async Task CreateCustomer_ConnectionFailure_ReconcilesByReference()
    {
        var customerLookups = 0;
        var customerCreates = 0;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                customerLookups++;
                return customerLookups == 1 ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                customerCreates++;
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                return Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            return Json(HttpStatusCode.NotFound, "{}");
        });

        var (service, db) = CreateService(handler);

        var enrollment = await service.SubscribeAsync(UserId, Email, "eshop-pro");

        Assert.IsTrue(enrollment.WasCreated);
        Assert.AreEqual(500, enrollment.Subscription.Id);
        Assert.AreEqual(1, customerCreates);
        Assert.AreEqual(2, customerLookups);

        var claim = await db.MaxioCustomerClaims.SingleAsync(c => c.UserId == UserId);
        Assert.AreEqual(100, claim.MaxioCustomerId);
    }

    [TestMethod]
    public async Task CreateSubscription_ConnectionFailure_ReconcilesByReference()
    {
        var subscriptionLookups = 0;
        var subscriptionCreates = 0;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                subscriptionLookups++;
                return subscriptionLookups == 1
                    ? Json(HttpStatusCode.NotFound, "{}")
                    : Json(HttpStatusCode.OK, SubscriptionJson);
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                subscriptionCreates++;
                throw new HttpRequestException("connection reset");
            }

            return Json(HttpStatusCode.NotFound, "{}");
        });

        var (service, db) = CreateService(handler);

        var enrollment = await service.SubscribeAsync(UserId, Email, "eshop-pro");

        Assert.IsFalse(enrollment.WasCreated);
        Assert.AreEqual(500, enrollment.Subscription.Id);
        Assert.AreEqual(1, subscriptionCreates);
        Assert.AreEqual(2, subscriptionLookups);

        var claim = await db.MaxioSubscriptionClaims.SingleAsync(c => c.UserId == UserId);
        Assert.AreEqual(500, claim.MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task CreateSubscription_UnknownOutcome_RemainsSettleableOnRetry()
    {
        var subscriptionExists = false;
        var subscriptionCreates = 0;
        var subscriptionLookups = 0;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                subscriptionLookups++;
                if (subscriptionLookups == 2)
                {
                    throw new HttpRequestException("lookup unavailable");
                }

                return subscriptionExists ? Json(HttpStatusCode.OK, SubscriptionJson) : Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                subscriptionCreates++;
                subscriptionExists = true;
                throw new HttpRequestException("connection reset");
            }

            return Json(HttpStatusCode.NotFound, "{}");
        });

        var databaseName = Guid.NewGuid().ToString();
        var (firstService, _) = CreateService(handler, databaseName);
        await Assert.ThrowsExceptionAsync<MaxioSubscriptionBillingException>(
            () => firstService.SubscribeAsync(UserId, Email, "eshop-pro"));

        var db = CreateDb(databaseName);
        var unknownClaim = await db.MaxioSubscriptionClaims.SingleAsync(c => c.UserId == UserId);
        Assert.IsNull(unknownClaim.MaxioSubscriptionId);
        Assert.AreEqual(1, subscriptionCreates);

        var (secondService, _) = CreateService(handler, databaseName);
        var enrollment = await secondService.SubscribeAsync(UserId, Email, "eshop-pro");

        Assert.IsFalse(enrollment.WasCreated);
        Assert.AreEqual(500, enrollment.Subscription.Id);
        Assert.AreEqual(1, subscriptionCreates);

        var settledClaim = await CreateDb(databaseName).MaxioSubscriptionClaims.SingleAsync(c => c.UserId == UserId);
        Assert.AreEqual(500, settledClaim.MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task GetMySubscriptions_RecoversCustomerMappingAfterRestart()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/100/subscriptions.json")
            {
                return Json(HttpStatusCode.OK, $"[{SubscriptionJson}]");
            }

            return Json(HttpStatusCode.NotFound, "{}");
        });

        var (service, db) = CreateService(handler);

        var subscriptions = await service.GetMySubscriptionsAsync(UserId);

        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual(500, subscriptions[0].Id);
        Assert.AreEqual("eshop-pro", subscriptions[0].PlanHandle);
        Assert.AreEqual("active", subscriptions[0].State);
        Assert.AreEqual(29900, subscriptions[0].PriceInCents);
        Assert.IsNotNull(subscriptions[0].NextBillingDate);

        var claim = await db.MaxioCustomerClaims.SingleAsync(c => c.UserId == UserId);
        Assert.AreEqual(100, claim.MaxioCustomerId);
    }

    private static (MaxioSubscriptionBillingService Service, CatalogContext Db) CreateService(StubHandler handler)
    {
        return CreateService(handler, Guid.NewGuid().ToString());
    }

    private static (MaxioSubscriptionBillingService Service, CatalogContext Db) CreateService(StubHandler handler, string databaseName)
    {
        var db = CreateDb(databaseName);

        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = RetryOptions.Disabled()
            });

        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        });

        var service = new MaxioSubscriptionBillingService(client, db, settings, new TestAppLogger<MaxioSubscriptionBillingService>());
        return (service, db);
    }

    private static CatalogContext CreateDb(string databaseName)
    {
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        return new CatalogContext(dbOptions);
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string?> Bodies { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class TestAppLogger<T> : IAppLogger<T>
    {
        public void LogInformation(string message, params object[] args)
        {
        }

        public void LogWarning(string message, params object[] args)
        {
        }

        public void LogError(string message, params object[] args)
        {
        }
    }
}
