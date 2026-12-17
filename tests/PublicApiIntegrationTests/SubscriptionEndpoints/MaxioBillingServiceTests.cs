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
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingServiceTests
{
    private const string UserId = "user-1";
    private const string Email = "user-1@example.com";
    private const string CustomerReference = "eshop-user:user-1";
    private const string SubscriptionReference = "eshop-sub:user-1";

    [TestMethod]
    public async Task GetPlansAsync_MapsPlansAndReportsTruncatedAtPageCap()
    {
        var pageJson = ProductPageJson(Enumerable.Range(1, 200)
            .Select(i => ProductJson(i, $"plan-{i}", $"Plan {i}"))
            .ToArray());
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, pageJson));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var result = await fixture.Service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(2000, result.Plans.Count);
        Assert.IsTrue(result.Truncated);
        Assert.AreEqual(10, handler.Requests.Count);
        Assert.IsTrue(handler.Requests.All(r => r.Uri.Query.Contains("per_page=200")));
        Assert.IsTrue(handler.Requests.Last().Uri.Query.Contains("page=10"));
        Assert.IsTrue(handler.Requests.First().Uri.AbsolutePath.Contains("/product_families/"));
        Assert.AreEqual(29900, result.Plans[0].PriceInCents);
        Assert.AreEqual(299m, result.Plans[0].Price);
        Assert.AreEqual("month", result.Plans[0].IntervalUnit);
        Assert.IsFalse(result.Plans[0].RequireCreditCard);
    }

    [TestMethod]
    public async Task GetPlansAsync_StopsOnShortPageAndSkipsArchived()
    {
        var pageJson = ProductPageJson(
            ProductJson(1, "eshop-pro", "Pro Plan"),
            ProductJson(2, "archived-plan", "Archived Plan", archived: true));
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, pageJson));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var result = await fixture.Service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(1, result.Plans.Count);
        Assert.AreEqual("eshop-pro", result.Plans[0].Handle);
        Assert.IsFalse(result.Truncated);
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_AndReplaysWithoutDuplicates()
    {
        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan"))));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, CustomerResponseJson(100, CustomerReference, Email)));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, SubscriptionResponseJson(500, SubscriptionReference)));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var first = await fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);
        var second = await fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(500, first.SubscriptionId);
        Assert.AreEqual(500, second.SubscriptionId);
        Assert.AreEqual("active", second.State);
        Assert.AreEqual(29900, second.PriceInCents);
        Assert.AreEqual(100, second.CustomerId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/customers.json")));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")));

        var customerBody = handler.Requests.First(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/customers.json")).Body!;
        StringAssert.Contains(customerBody, "\"reference\":\"eshop-user:user-1\"");
        StringAssert.Contains(customerBody, "\"email\":\"user-1@example.com\"");

        var subscriptionBody = handler.Requests.First(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")).Body!;
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"customer_id\":100");
        StringAssert.Contains(subscriptionBody, "\"reference\":\"eshop-sub:user-1\"");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task SubscribeAsync_ConcurrentRequests_CreateOnlyOneSubscription()
    {
        var customerPosts = 0;
        var subscriptionPosts = 0;
        var handler = new StubHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan")));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                Interlocked.Increment(ref customerPosts);
                await Task.Delay(200);
                return Json(HttpStatusCode.Created, CustomerResponseJson(100, CustomerReference, Email));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                Interlocked.Increment(ref subscriptionPosts);
                await Task.Delay(200);
                return Json(HttpStatusCode.Created, SubscriptionResponseJson(500, SubscriptionReference));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var databaseName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var client = CreateClient(handler);
        var firstService = CreateService(client, databaseName, root);
        var secondService = CreateService(client, databaseName, root);

        var tasks = new[]
        {
            SubscribeCapturingAsync(firstService),
            SubscribeCapturingAsync(secondService)
        };
        var outcomes = await Task.WhenAll(tasks);

        Assert.AreEqual(1, customerPosts);
        Assert.AreEqual(1, subscriptionPosts);
        Assert.AreEqual(1, outcomes.Count(o => o.Success));
        Assert.AreEqual(1, outcomes.Count(o => !o.Success && o.Error!.StatusCode == 409));
    }

    [TestMethod]
    public async Task SubscribeAsync_Provider422_ReleasesClaimAndAllowsRetry()
    {
        var subscriptionAttempts = 0;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan"))));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, CustomerResponseJson(100, CustomerReference, Email)));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                var attempt = Interlocked.Increment(ref subscriptionAttempts);
                if (attempt == 1)
                {
                    return Task.FromResult(Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"No payment method was on file\"]}"));
                }

                return Task.FromResult(Json(HttpStatusCode.Created, SubscriptionResponseJson(501, SubscriptionReference)));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsTrue(ex.Errors.Any(e => e.Contains("No payment method")));
        Assert.AreEqual(0, await fixture.Db.MaxioSubscriptionClaims.CountAsync());

        var retry = await fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(501, retry.SubscriptionId);
        Assert.AreEqual(2, subscriptionAttempts);
        Assert.AreEqual(1, await fixture.Db.MaxioSubscriptionClaims.CountAsync());
    }

    [TestMethod]
    public async Task SubscribeAsync_ConnectionFailure_ReconcilesSubscription()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan"))));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, CustomerResponseJson(100, CustomerReference, Email)));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, SubscriptionResponseJson(777, SubscriptionReference)));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var result = await fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(777, result.SubscriptionId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.EndsWith("/subscriptions/lookup.json")));
        var claim = await fixture.Db.MaxioSubscriptionClaims.SingleAsync();
        Assert.AreEqual(MaxioClaimState.Complete, claim.State);
        Assert.AreEqual(777, claim.MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task SubscribeAsync_UnknownSubscriptionOutcome_SettlesOnNextRequest()
    {
        var lookupAttempts = 0;
        var subscriptionPosts = 0;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan"))));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, CustomerResponseJson(100, CustomerReference, Email)));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                Interlocked.Increment(ref subscriptionPosts);
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                var attempt = Interlocked.Increment(ref lookupAttempts);
                if (attempt == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                return Task.FromResult(Json(HttpStatusCode.OK, SubscriptionResponseJson(888, SubscriptionReference)));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None));
        Assert.AreEqual(503, ex.StatusCode);

        var unknownClaim = await fixture.Db.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.AreEqual(MaxioClaimState.Unknown, unknownClaim.State);
        Assert.AreEqual(1, subscriptionPosts);

        var settled = await fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(888, settled.SubscriptionId);
        Assert.AreEqual(1, subscriptionPosts);
        Assert.AreEqual(2, lookupAttempts);
        var claim = await fixture.Db.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.AreEqual(MaxioClaimState.Complete, claim.State);
        Assert.AreEqual(888, claim.MaxioSubscriptionId);
    }

    [TestMethod]
    public async Task SubscribeAsync_CustomerConnectionFailure_ReconcilesCustomer()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan"))));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                if (request.RequestUri.Query.Contains("reference="))
                {
                    return Task.FromResult(Json(HttpStatusCode.OK, CustomerResponseJson(101, CustomerReference, Email)));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.Created, SubscriptionResponseJson(502, SubscriptionReference, customerId: 101)));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var result = await fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(502, result.SubscriptionId);
        Assert.AreEqual(101, result.CustomerId);
        var link = await fixture.Db.MaxioCustomerLinks.AsNoTracking().SingleAsync();
        Assert.AreEqual(MaxioClaimState.Complete, link.State);
        Assert.AreEqual(101, link.MaxioCustomerId);
    }

    [TestMethod]
    public async Task SubscribeAsync_CustomerConnectionFailure_WhenLookupMisses_MarksUnknown()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ProductPageJson(ProductJson(1, "eshop-pro", "Pro Plan"))));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => fixture.Service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None));

        Assert.AreEqual(503, ex.StatusCode);
        var link = await fixture.Db.MaxioCustomerLinks.AsNoTracking().SingleAsync();
        Assert.AreEqual(MaxioClaimState.Unknown, link.State);
        Assert.IsNull(link.MaxioCustomerId);
    }

    [TestMethod]
    public async Task GetMySubscriptionsAsync_ReturnsEmptyWhenCustomerNotFound()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var subscriptions = await fixture.Service.GetMySubscriptionsAsync(UserId, Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(0, subscriptions.Count);
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task GetMySubscriptionsAsync_MapsProviderSubscriptions()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, CustomerResponseJson(100, CustomerReference, Email)));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/100/subscriptions.json"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, $"[{SubscriptionResponseJson(500, SubscriptionReference)}]"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var fixture = CreateFixture(handler);

        var subscriptions = await fixture.Service.GetMySubscriptionsAsync(UserId, Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual(500, subscriptions[0].SubscriptionId);
        Assert.AreEqual("eshop-pro", subscriptions[0].ProductHandle);
        Assert.AreEqual("Pro Plan", subscriptions[0].ProductName);
        Assert.AreEqual(29900, subscriptions[0].PriceInCents);
        Assert.AreEqual("active", subscriptions[0].State);
        Assert.IsNotNull(subscriptions[0].NextBillingDate);
    }

    [TestMethod]
    public async Task AppIdentityDbContext_PrimaryKeyRejectsDuplicateClaim()
    {
        var databaseName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var now = DateTimeOffset.UtcNow;

        await using (var first = CreateDb(databaseName, root))
        {
            first.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
            {
                UserId = UserId,
                Reference = SubscriptionReference,
                ProductHandle = "eshop-pro",
                State = MaxioClaimState.Pending,
                CreatedAt = now,
                UpdatedAt = now
            });
            await first.SaveChangesAsync();
        }

        await using (var second = CreateDb(databaseName, root))
        {
            second.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
            {
                UserId = UserId,
                Reference = SubscriptionReference,
                ProductHandle = "eshop-pro",
                State = MaxioClaimState.Pending,
                CreatedAt = now,
                UpdatedAt = now
            });

            var threw = false;
            try
            {
                await second.SaveChangesAsync();
            }
            catch (Exception)
            {
                threw = true;
            }

            Assert.IsTrue(threw, "In-memory primary key must reject a duplicate subscription claim.");
        }
    }

    private static async Task<SubscribeOutcome> SubscribeCapturingAsync(MaxioBillingService service)
    {
        try
        {
            var dto = await service.SubscribeAsync(UserId, Email, Email, "eshop-pro", Guid.NewGuid(), CancellationToken.None);
            return new SubscribeOutcome(true, dto, null);
        }
        catch (BillingException ex)
        {
            return new SubscribeOutcome(false, null, ex);
        }
    }

    private static ServiceFixture CreateFixture(StubHandler handler)
    {
        var databaseName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var client = CreateClient(handler);
        var db = CreateDb(databaseName, root);
        var service = CreateService(client, db);
        return new ServiceFixture(service, db, client);
    }

    private static MaxioAdvancedBillingClient CreateClient(StubHandler handler)
    {
        return new MaxioAdvancedBillingClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(5),
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Server = new ServerOptions
                {
                    Production = new ProductionOptions
                    {
                        Us = new ProductionOptions.UsOptions
                        {
                            BaseUrl = "https://maxio.test",
                            Site = "test-site"
                        }
                    }
                },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
            });
    }

    private static MaxioBillingService CreateService(MaxioAdvancedBillingClient client, string databaseName, InMemoryDatabaseRoot root)
    {
        return CreateService(client, CreateDb(databaseName, root));
    }

    private static MaxioBillingService CreateService(MaxioAdvancedBillingClient client, AppIdentityDbContext db)
    {
        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        });

        return new MaxioBillingService(client, db, settings, NullLogger<MaxioBillingService>.Instance);
    }

    private static AppIdentityDbContext CreateDb(string databaseName, InMemoryDatabaseRoot root)
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(databaseName, root)
            .Options;
        return new AppIdentityDbContext(options);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static string ProductPageJson(params string[] products)
    {
        return "[" + string.Join(",", products.Select(product => "{\"product\":" + product + "}")) + "]";
    }

    private static string ProductJson(int id, string handle, string name, bool archived = false)
    {
        if (archived)
        {
            return JsonSerializer.Serialize(new
            {
                id,
                name,
                handle,
                price_in_cents = 29900,
                interval = 1,
                interval_unit = "month",
                require_credit_card = false,
                taxable = false,
                archived_at = "2026-01-01T00:00:00Z"
            });
        }

        return JsonSerializer.Serialize(new
        {
            id,
            name,
            handle,
            price_in_cents = 29900,
            interval = 1,
            interval_unit = "month",
            require_credit_card = false,
            taxable = false
        });
    }

    private static string CustomerResponseJson(int id, string reference, string email)
    {
        return JsonSerializer.Serialize(new
        {
            customer = new
            {
                id,
                reference,
                email,
                first_name = "user-1",
                last_name = "user-1"
            }
        });
    }

    private static string SubscriptionResponseJson(int id, string reference, string handle = "eshop-pro", string state = "active", int customerId = 100)
    {
        return JsonSerializer.Serialize(new
        {
            subscription = new
            {
                id,
                state,
                product_price_in_cents = 29900,
                next_assessment_at = "2027-01-18T00:00:00Z",
                current_period_ends_at = "2027-01-18T00:00:00Z",
                reference,
                currency = "USD",
                product = new
                {
                    id = 1,
                    name = "Pro Plan",
                    handle,
                    price_in_cents = 29900,
                    interval = 1,
                    interval_unit = "month"
                },
                customer = new { id = customerId }
            }
        });
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _responder;

        public StubHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public ConcurrentQueue<RecordedRequest> Requests { get; } = new ConcurrentQueue<RecordedRequest>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue(new RecordedRequest(request.Method, request.RequestUri!, body));

            var response = await _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Body);

    private sealed record ServiceFixture(MaxioBillingService Service, AppIdentityDbContext Db, MaxioAdvancedBillingClient Client);

    private sealed record SubscribeOutcome(bool Success, SubscriptionDto? Dto, BillingException? Error);
}
