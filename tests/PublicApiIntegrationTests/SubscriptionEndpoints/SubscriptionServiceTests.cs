using System;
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
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private const string FamilyHandle = "test-family";

    [TestMethod]
    public async Task GetPlansReturnsNonArchivedPlansAndSendsExpectedRequest()
    {
        var handler = new StubHandler((request, _) =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsTrue(request.RequestUri!.AbsolutePath.Contains("/product_families/"));
            Assert.IsTrue(request.RequestUri.AbsolutePath.EndsWith("/products.json"));
            Assert.IsTrue(request.RequestUri.Query.Contains("per_page=200"));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.IsTrue(request.RequestUri.AbsolutePath.Contains(FamilyHandle));

            return Task.FromResult(Json(HttpStatusCode.OK, new object[]
            {
                new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) },
                new { product = ProductJson(2, "basic-plan", "Basic Plan", 2900, archived: false) },
                new { product = ProductJson(3, "old-plan", "Old Plan", 100, archived: true) }
            }));
        });

        var service = CreateService(handler, CreateDb("plans-success"));

        var result = await service.GetPlansAsync(CancellationToken.None);

        Assert.IsFalse(result.Truncated);
        Assert.AreEqual(2, result.Plans.Count);
        Assert.IsTrue(result.Plans.Any(p => p.Handle == "eshop-pro" && p.PriceInCents == 29900));
        Assert.IsTrue(result.Plans.Any(p => p.Handle == "basic-plan" && p.Price == 29m));
        Assert.IsFalse(result.Plans.Any(p => p.Handle == "old-plan"));
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task GetPlansReportsTruncationAtPageCap()
    {
        var pageCounter = 0;
        var handler = new StubHandler((_, _) =>
        {
            var page = Interlocked.Increment(ref pageCounter);
            var pageItems = Enumerable.Range(0, 200)
                .Select(i =>
                {
                    var id = ((page - 1) * 200) + i;
                    return new { product = ProductJson(id, $"plan-{id}", $"Plan {id}", 100 + id, archived: false) };
                })
                .ToArray();
            return Task.FromResult(Json(HttpStatusCode.OK, pageItems));
        });

        var service = CreateService(handler, CreateDb("plans-truncated"));

        var result = await service.GetPlansAsync(CancellationToken.None);

        Assert.IsTrue(result.Truncated);
        Assert.AreEqual(2000, result.Plans.Count);
        Assert.AreEqual(10, handler.Requests.Count);
        Assert.IsTrue(handler.Requests[1].Uri.Query.Contains("page=2"));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndReturnsDetails()
    {
        var profile = new CustomerProfile("shopper@example.com", "shopper@example.com", "Shopper", "Example");
        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, new object[]
                {
                    new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                Assert.IsTrue(body!.Contains("\"reference\":\"shopper@example.com\""));
                Assert.IsTrue(body.Contains("\"email\":\"shopper@example.com\""));
                return Task.FromResult(Json(HttpStatusCode.Created, new
                {
                    customer = new { id = 42, reference = "shopper@example.com", email = "shopper@example.com" }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                Assert.IsTrue(body!.Contains("\"product_handle\":\"eshop-pro\""));
                Assert.IsTrue(body.Contains("\"customer_id\":42"));
                Assert.IsTrue(body.Contains("\"payment_collection_method\":\"remittance\""));
                Assert.IsTrue(body.Contains("\"reference\":\"eshop-eshop-pro-shopper@example.com\""));
                return Task.FromResult(Json(HttpStatusCode.Created, new
                {
                    subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-shopper@example.com")
                }));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var db = CreateDb("subscribe-success");
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(profile, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual(99, result.Subscription.SubscriptionId);
        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", result.Subscription.PlanName);
        Assert.AreEqual(29900, result.Subscription.PriceInCents);
        Assert.AreEqual(299m, result.Subscription.Price);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.IsNotNull(result.Subscription.NextBillingDate);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));
        Assert.AreEqual(1, db.MaxioCustomers.Count());
        Assert.AreEqual(1, db.MaxioSubscriptionClaims.Count());
        Assert.AreEqual(MaxioClaimStates.Ready, db.MaxioCustomers.Single().State);
        Assert.AreEqual(MaxioClaimStates.Ready, db.MaxioSubscriptionClaims.Single().State);
    }

    [TestMethod]
    public async Task SubscribeDoubleClickReturnsExistingSubscriptionWithoutSecondCreate()
    {
        var profile = new CustomerProfile("double@example.com", "double@example.com", "Double", "Click");
        var created = false;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, new object[]
                {
                    new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, new
                {
                    customer = new { id = 42, reference = "double@example.com" }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return created
                    ? Task.FromResult(Json(HttpStatusCode.OK, new
                    {
                        subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-double@example.com")
                    }))
                    : Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                created = true;
                return Task.FromResult(Json(HttpStatusCode.Created, new
                {
                    subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-double@example.com")
                }));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var db = CreateDb("subscribe-double-click");
        var service = CreateService(handler, db);

        var first = await service.SubscribeAsync(profile, "eshop-pro", CancellationToken.None);
        var second = await service.SubscribeAsync(profile, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.SubscriptionId, second.Subscription.SubscriptionId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task SubscribeReconcilesConnectionFailureAfterProviderCreatedSubscription()
    {
        var profile = new CustomerProfile("reconcile@example.com", "reconcile@example.com", "Reconcile", "User");
        var postAttempted = false;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, new object[]
                {
                    new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, new { customer = new { id = 42, reference = "reconcile@example.com" } }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return postAttempted
                    ? Task.FromResult(Json(HttpStatusCode.OK, new
                    {
                        subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-reconcile@example.com")
                    }))
                    : Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                postAttempted = true;
                throw new HttpRequestException("connection reset after provider may have acted");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var db = CreateDb("subscribe-reconcile-subscription");
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(profile, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual(99, result.Subscription.SubscriptionId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));
        Assert.AreEqual(MaxioClaimStates.Ready, db.MaxioSubscriptionClaims.Single().State);
        Assert.AreEqual(99, db.MaxioSubscriptionClaims.Single().MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task SubscribeReconcilesConnectionFailureAfterProviderCreatedCustomer()
    {
        var profile = new CustomerProfile("reconcile-customer@example.com", "reconcile-customer@example.com", "Reconcile", "Customer");
        var customerPostAttempted = false;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, new object[]
                {
                    new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return customerPostAttempted
                    ? Task.FromResult(Json(HttpStatusCode.OK, new { customer = new { id = 42, reference = "reconcile-customer@example.com" } }))
                    : Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                customerPostAttempted = true;
                throw new HttpRequestException("connection reset after provider may have acted");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, new
                {
                    subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-reconcile-customer@example.com")
                }));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var db = CreateDb("subscribe-reconcile-customer");
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(profile, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")));
        Assert.AreEqual(MaxioClaimStates.Ready, db.MaxioCustomers.Single().State);
        Assert.AreEqual(42, db.MaxioCustomers.Single().MaxioCustomerId);
    }

    [TestMethod]
    public async Task Subscribe422ReleasesClaimAndMapsProviderRejection()
    {
        var profile = new CustomerProfile("reject@example.com", "reject@example.com", "Reject", "User");
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, new object[]
                {
                    new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) }
                }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, new { customer = new { id = 42, reference = "reject@example.com" } }));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Task.FromResult(Json((HttpStatusCode)422, new { errors = new[] { "No payment method was on file for the $299.00 balance" } }));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var db = CreateDb("subscribe-422");
        var service = CreateService(handler, db);

        var exception = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => service.SubscribeAsync(profile, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(422, exception.StatusCode);
        Assert.IsTrue(exception.Message.Contains("No payment method was on file"));
        Assert.AreEqual(0, db.MaxioSubscriptionClaims.Count());
        Assert.AreEqual(1, db.MaxioCustomers.Count());
    }

    [TestMethod]
    public async Task ConcurrentSubscribeRequestsCreateOnlyOneSubscription()
    {
        var profile = new CustomerProfile("race@example.com", "race@example.com", "Race", "User");
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using (var seedDb = new CatalogContext(dbOptions))
        {
            var mapping = new MaxioCustomerMapping(profile.UserIdentity, profile.UserIdentity);
            mapping.MarkReady(42);
            seedDb.MaxioCustomers.Add(mapping);
            await seedDb.SaveChangesAsync();
        }

        var subscriptionCreated = false;
        var sync = new object();
        var handler = new StubHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new object[]
                {
                    new { product = ProductJson(1, "eshop-pro", "Pro Plan", 29900, archived: false) }
                });
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                lock (sync)
                {
                    if (subscriptionCreated)
                    {
                        return Json(HttpStatusCode.OK, new
                        {
                            subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-race@example.com")
                        });
                    }
                }

                return Json(HttpStatusCode.NotFound, new { errors = new[] { "Not found" } });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                await Task.Delay(150);
                lock (sync)
                {
                    subscriptionCreated = true;
                }

                return Json(HttpStatusCode.Created, new
                {
                    subscription = SubscriptionJson(99, "active", 29900, "eshop-pro", "Pro Plan", "eshop-eshop-pro-race@example.com")
                });
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var service1 = CreateService(handler, new CatalogContext(dbOptions));
        var service2 = CreateService(handler, new CatalogContext(dbOptions));

        var outcomes = await Task.WhenAll(
            TrySubscribeAsync(service1, profile, "eshop-pro"),
            TrySubscribeAsync(service2, profile, "eshop-pro"));

        Assert.IsTrue(outcomes.Any(o => o.Result is not null && o.Result.Created));
        Assert.IsTrue(outcomes.All(o => o.Error is null || o.Error.StatusCode == 409));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));

        using var verifyDb = new CatalogContext(dbOptions);
        Assert.AreEqual(1, verifyDb.MaxioSubscriptionClaims.Count());
        Assert.AreEqual(MaxioClaimStates.Ready, verifyDb.MaxioSubscriptionClaims.Single().State);
    }

    [TestMethod]
    public async Task GetMySubscriptionsReturnsSubscriptionsAndReportsTruncation()
    {
        var profile = new CustomerProfile("mine@example.com", "mine@example.com", "Mine", "User");
        var db = CreateDb("my-subscriptions-truncated");
        var mapping = new MaxioCustomerMapping(profile.UserIdentity, profile.UserIdentity);
        mapping.MarkReady(42);
        db.MaxioCustomers.Add(mapping);
        await db.SaveChangesAsync();

        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json"))
            {
                Assert.IsTrue(request.RequestUri.Query.Contains("customer_id=42"));
                Assert.IsTrue(request.RequestUri.Query.Contains("per_page=200"));
                var items = Enumerable.Range(0, 200)
                    .Select(i => new
                    {
                        subscription = SubscriptionJson(1000 + i, "active", 2900, "basic-plan", "Basic Plan", $"ref-{i}")
                    })
                    .ToArray();
                return Task.FromResult(Json(HttpStatusCode.OK, items));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var service = CreateService(handler, db);

        var result = await service.GetMySubscriptionsAsync(profile.UserIdentity, CancellationToken.None);

        Assert.IsTrue(result.Truncated);
        Assert.AreEqual(2000, result.Subscriptions.Count);
        Assert.AreEqual(10, handler.Requests.Count);
        Assert.AreEqual("basic-plan", result.Subscriptions[0].PlanHandle);
        Assert.AreEqual("active", result.Subscriptions[0].State);
    }

    private static async Task<(SubscribeResult? Result, SubscriptionException? Error)> TrySubscribeAsync(
        ISubscriptionService service,
        CustomerProfile profile,
        string planHandle)
    {
        try
        {
            var result = await service.SubscribeAsync(profile, planHandle, CancellationToken.None);
            return (result, null);
        }
        catch (SubscriptionException ex)
        {
            return (null, ex);
        }
    }

    private static SubscriptionService CreateService(StubHandler handler, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";

        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = FamilyHandle,
            BaseUrl = "https://maxio.test"
        };

        return new SubscriptionService(
            client,
            db,
            Options.Create(settings),
            NullLogger<SubscriptionService>.Instance);
    }

    private static CatalogContext CreateDb(string databaseName)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        return new CatalogContext(options);
    }

    private static object ProductJson(int id, string handle, string name, long priceInCents, bool archived)
    {
        return new
        {
            id,
            handle,
            name,
            description = name,
            price_in_cents = priceInCents,
            interval = 1,
            interval_unit = "month",
            archived_at = archived ? "2026-01-01T00:00:00Z" : null,
            require_credit_card = false,
            taxable = false,
            product_price_point_id = 500 + id,
            product_price_point_handle = $"pp-{id}"
        };
    }

    private static object SubscriptionJson(
        int id,
        string state,
        long priceInCents,
        string planHandle,
        string planName,
        string reference)
    {
        return new
        {
            id,
            state,
            product_price_in_cents = priceInCents,
            next_assessment_at = "2027-01-17T12:00:00Z",
            current_period_ends_at = "2027-01-17T12:00:00Z",
            created_at = "2026-12-17T12:00:00Z",
            reference,
            product = new { handle = planHandle, name = planName, price_in_cents = priceInCents },
            customer = new { id = 42 }
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, object payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Body)
    {
        public string Path => Uri.AbsolutePath;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _responder;
        private readonly object _sync = new object();
        private readonly List<CapturedRequest> _requests = new List<CapturedRequest>();

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToList();
                }
            }
        }

        public StubHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_sync)
            {
                _requests.Add(new CapturedRequest(request.Method, request.RequestUri!, body));
            }

            var response = await _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }
}
