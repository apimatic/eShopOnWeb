using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private const string UserId = "demouser@microsoft.com";

    [TestMethod]
    public async Task SubscribeIsIdempotentOnSequentialDoubleClick()
    {
        var handler = new StubMaxioHandler();
        handler.CustomerExists = false;
        var service = CreateService(handler, out var db);

        var first = await service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None);
        var second = await service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(101, first.Id);
        Assert.AreEqual(101, second.Id);
        Assert.AreEqual("active", first.State);
        Assert.AreEqual("eshop-pro", first.PlanHandle);
        Assert.AreEqual(29900, first.PriceInCents);
        Assert.IsNotNull(first.NextBillingDate);
        Assert.AreEqual(1, handler.CreateCustomerCalls);
        Assert.AreEqual(1, handler.CreateSubscriptionCalls);
        Assert.AreEqual(1, handler.FindSubscriptionCalls);
        Assert.AreEqual(1, db.MaxioCustomerLinks.Count());
        Assert.AreEqual(1, db.MaxioSubscriptionClaims.Count());
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickCreatesOnlyOneCustomerAndSubscription()
    {
        var handler = new StubMaxioHandler
        {
            CustomerExists = false,
            CreateDelay = TimeSpan.FromMilliseconds(150)
        };
        var dbName = Guid.NewGuid().ToString();

        var tasks = new[]
        {
            SubscribeWithNewContext(handler, dbName),
            SubscribeWithNewContext(handler, dbName)
        };

        var outcomes = await Task.WhenAll(tasks.Select(async task =>
        {
            try
            {
                return (Subscription: await task, Error: (SubscriptionBillingException?)null);
            }
            catch (SubscriptionBillingException ex)
            {
                return (Subscription: (SubscriptionDto?)null, Error: ex);
            }
        }));

        Assert.AreEqual(1, handler.CreateCustomerCalls);
        Assert.AreEqual(1, handler.CreateSubscriptionCalls);
        Assert.IsTrue(outcomes.Any(o => o.Subscription is not null));
        Assert.IsTrue(outcomes.All(o => o.Subscription is not null || o.Error!.StatusCode == 409));
        Assert.AreEqual(1, outcomes.Count(o => o.Subscription is not null));

        using var verifyDb = new CatalogContext(BuildDbOptions(dbName));
        Assert.AreEqual(1, verifyDb.MaxioCustomerLinks.Count());
        Assert.AreEqual(1, verifyDb.MaxioSubscriptionClaims.Count());
        Assert.AreEqual(MaxioClaimState.Settled, verifyDb.MaxioCustomerLinks.Single().State);
        Assert.AreEqual(MaxioClaimState.Settled, verifyDb.MaxioSubscriptionClaims.Single().State);
    }

    [TestMethod]
    public async Task UnknownCustomerOutcomeIsReconciledByReference()
    {
        var handler = new StubMaxioHandler
        {
            CustomerExists = false,
            ThrowOnCreateCustomer = true,
            CustomerExistsAfterCreateFailure = true
        };
        var service = CreateService(handler, out _);

        var result = await service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(101, result.Id);
        Assert.AreEqual(1, handler.CreateCustomerCalls);
        Assert.AreEqual(1, handler.CreateSubscriptionCalls);
        Assert.IsTrue(handler.LookupCustomerCalls >= 1);
    }

    [TestMethod]
    public async Task UnknownSubscriptionOutcomeIsReconciledByReference()
    {
        var handler = new StubMaxioHandler
        {
            CustomerExists = false,
            ThrowOnCreateSubscription = true,
            SubscriptionExistsAfterCreateFailure = true
        };
        var service = CreateService(handler, out _);

        var result = await service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(101, result.Id);
        Assert.AreEqual(1, handler.CreateCustomerCalls);
        Assert.AreEqual(1, handler.CreateSubscriptionCalls);
        Assert.IsTrue(handler.FindSubscriptionCalls >= 1);
    }

    [TestMethod]
    public async Task PlansAreTruncatedWhenPageCapReached()
    {
        var handler = new StubMaxioHandler
        {
            ProductsPerPage = 200
        };
        var service = CreateService(handler, out _);

        var result = await service.GetPlansAsync(CancellationToken.None);

        Assert.IsTrue(result.Truncated);
        Assert.AreEqual(2000, result.Plans.Count);
        Assert.AreEqual(10, handler.ListProductsCalls);
    }

    [TestMethod]
    public async Task ProviderRejectionReleasesSubscriptionClaimAndMapsStatus()
    {
        var handler = new StubMaxioHandler
        {
            CustomerExists = false,
            SubscriptionRejectionStatus = HttpStatusCode.UnprocessableEntity,
            SubscriptionRejectionBody = """{"errors":["Product is not available"]}"""
        };
        var service = CreateService(handler, out var db);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsTrue(ex.Message.Contains("Product is not available"));
        Assert.AreEqual(1, handler.CreateSubscriptionCalls);
        Assert.AreEqual(0, db.MaxioSubscriptionClaims.Count());
    }

    [TestMethod]
    public async Task WriteRetriesAreDisabledForProviderTransientFailure()
    {
        var handler = new StubMaxioHandler
        {
            CustomerExists = false,
            CreateCustomerRejectionStatus = HttpStatusCode.ServiceUnavailable,
            CreateCustomerRejectionBody = """{"errors":["temporarily unavailable"]}"""
        };
        var service = CreateService(handler, out _);

        await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(1, handler.CreateCustomerCalls);
        Assert.AreEqual(0, handler.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeCallingMaxioWrite()
    {
        var handler = new StubMaxioHandler();
        var service = CreateService(handler, out _);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(UserId, "does-not-exist", CancellationToken.None));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual(0, handler.CreateCustomerCalls);
        Assert.AreEqual(0, handler.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsMappedSubscriptionsForLinkedCustomer()
    {
        var handler = new StubMaxioHandler { CustomerExists = true };
        var service = CreateService(handler, out var db);

        var result = await service.GetMySubscriptionsAsync(UserId, CancellationToken.None);

        Assert.AreEqual(1, result.Subscriptions.Count);
        Assert.AreEqual(101, result.Subscriptions[0].Id);
        Assert.AreEqual("eshop-pro", result.Subscriptions[0].PlanHandle);
        Assert.AreEqual("active", result.Subscriptions[0].State);
        Assert.AreEqual(29900, result.Subscriptions[0].PriceInCents);
        Assert.IsNotNull(result.Subscriptions[0].NextBillingDate);
        Assert.AreEqual(1, handler.ListSubscriptionsCalls);
        Assert.AreEqual(1, db.MaxioCustomerLinks.Count());
    }

    private static MaxioSubscriptionService CreateService(StubMaxioHandler handler, out CatalogContext db)
    {
        db = new CatalogContext(BuildDbOptions(Guid.NewGuid().ToString()));
        return CreateService(handler, db);
    }

    private static MaxioSubscriptionService CreateService(StubMaxioHandler handler, CatalogContext db)
    {
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler, disposeHandler: false),
            new MaxioAdvancedBillingClientOptions
            {
                Timeout = TimeSpan.FromSeconds(10),
                BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
            });

        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        });

        return new MaxioSubscriptionService(
            client,
            db,
            settings,
            NullLogger<MaxioSubscriptionService>.Instance,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    }

    private static async Task<SubscriptionDto> SubscribeWithNewContext(StubMaxioHandler handler, string dbName)
    {
        using var db = new CatalogContext(BuildDbOptions(dbName));
        var service = CreateService(handler, db);
        return await service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None);
    }

    private static DbContextOptions<CatalogContext> BuildDbOptions(string dbName)
    {
        return new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
    }

    private sealed class StubMaxioHandler : HttpMessageHandler
    {
        private readonly object _lock = new();
        private int _customerId = 50;
        private int _subscriptionId = 100;
        private bool _subscriptionCreated;

        public bool CustomerExists { get; set; } = true;
        public bool CustomerExistsAfterCreateFailure { get; set; }
        public bool SubscriptionExistsAfterCreateFailure { get; set; }
        public bool ThrowOnCreateCustomer { get; set; }
        public bool ThrowOnCreateSubscription { get; set; }
        public TimeSpan CreateDelay { get; set; }
        public int ProductsPerPage { get; set; } = 2;
        public HttpStatusCode? CreateCustomerRejectionStatus { get; set; }
        public string? CreateCustomerRejectionBody { get; set; }
        public HttpStatusCode? SubscriptionRejectionStatus { get; set; }
        public string? SubscriptionRejectionBody { get; set; }

        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }
        public int FindSubscriptionCalls { get; private set; }
        public int LookupCustomerCalls { get; private set; }
        public int ListProductsCalls { get; private set; }
        public int ListSubscriptionsCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;

            if (request.Method == HttpMethod.Get && path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return ListProducts(path, query);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return LookupCustomer(query);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return await CreateCustomer(cancellationToken);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return LookupSubscription(query);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return await CreateSubscription(cancellationToken);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json"))
            {
                return ListSubscriptions(query);
            }

            return Json(HttpStatusCode.NotFound, "{}");
        }

        private HttpResponseMessage ListProducts(string path, string query)
        {
            int page = 1;
            var parts = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var kv = part.Split('=');
                if (kv.Length != 2) continue;
                if (kv[0] == "page") int.TryParse(kv[1], out page);
            }

            lock (_lock)
            {
                ListProductsCalls++;
            }

            var products = new List<object>();
            var perPage = ProductsPerPage;
            var baseIndex = (page - 1) * perPage;
            for (var i = 0; i < perPage; i++)
            {
                var index = baseIndex + i;
                products.Add(new
                {
                    product = new
                    {
                        id = index + 1,
                        name = index == 0 ? "Pro Plan" : $"Plan {index}",
                        handle = index == 0 ? "eshop-pro" : $"plan-{index}",
                        description = "Plan description",
                        price_in_cents = index == 0 ? 29900 : 2900,
                        interval = 1,
                        interval_unit = "month",
                        require_credit_card = false,
                        taxable = false
                    }
                });
            }

            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(products));
        }

        private HttpResponseMessage LookupCustomer(string query)
        {
            bool exists;
            lock (_lock)
            {
                LookupCustomerCalls++;
                exists = CustomerExists || (CustomerExistsAfterCreateFailure && CreateCustomerCalls > 0);
            }

            if (!exists)
            {
                return Json(HttpStatusCode.NotFound, "{}");
            }

            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                customer = new
                {
                    id = _customerId,
                    reference = UserId,
                    email = UserId
                }
            }));
        }

        private async Task<HttpResponseMessage> CreateCustomer(CancellationToken cancellationToken)
        {
            if (CreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateDelay, cancellationToken);
            }

            lock (_lock)
            {
                CreateCustomerCalls++;
            }

            if (CreateCustomerRejectionStatus.HasValue)
            {
                return Json(CreateCustomerRejectionStatus.Value, CreateCustomerRejectionBody ?? "{}");
            }

            if (ThrowOnCreateCustomer)
            {
                throw new HttpRequestException("connection reset");
            }

            CustomerExists = true;
            return Json(HttpStatusCode.Created, JsonSerializer.Serialize(new
            {
                customer = new
                {
                    id = _customerId,
                    reference = UserId,
                    email = UserId
                }
            }));
        }

        private HttpResponseMessage LookupSubscription(string query)
        {
            bool exists;
            lock (_lock)
            {
                FindSubscriptionCalls++;
                exists = _subscriptionCreated || (SubscriptionExistsAfterCreateFailure && CreateSubscriptionCalls > 0);
            }

            if (!exists)
            {
                return Json(HttpStatusCode.NotFound, "{}");
            }

            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                subscription = SubscriptionPayload()
            }));
        }

        private async Task<HttpResponseMessage> CreateSubscription(CancellationToken cancellationToken)
        {
            if (CreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateDelay, cancellationToken);
            }

            lock (_lock)
            {
                CreateSubscriptionCalls++;
            }

            if (SubscriptionRejectionStatus.HasValue)
            {
                return Json(SubscriptionRejectionStatus.Value, SubscriptionRejectionBody ?? "{}");
            }

            if (ThrowOnCreateSubscription)
            {
                throw new HttpRequestException("connection reset");
            }

            _subscriptionCreated = true;
            return Json(HttpStatusCode.Created, JsonSerializer.Serialize(new
            {
                subscription = SubscriptionPayload()
            }));
        }

        private HttpResponseMessage ListSubscriptions(string query)
        {
            lock (_lock)
            {
                ListSubscriptionsCalls++;
            }

            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new[]
            {
                new { subscription = SubscriptionPayload() }
            }));
        }

        private object SubscriptionPayload()
        {
            return new
            {
                id = _subscriptionId + 1,
                state = "active",
                product_price_in_cents = 29900,
                next_assessment_at = "2027-01-18T00:00:00Z",
                current_period_ends_at = "2027-01-18T00:00:00Z",
                reference = "eshop-sub-test",
                product = new { handle = "eshop-pro", name = "Pro Plan" },
                customer = new { id = _customerId }
            };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body)
        {
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
