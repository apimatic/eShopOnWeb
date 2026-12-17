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
using Microsoft.eShopWeb.ApplicationCore.Entities.Maxio;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    private const string UserName = "demouser@microsoft.com";

    [Fact]
    public async Task GetPlansAsync_MapsActiveProducts()
    {
        var handler = new StubHandler((request, _) =>
            Json(HttpStatusCode.OK, ProductsJson(("eshop-pro", 29900), ("basic-plan", 2900))));
        using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.GetPlansAsync();

        Assert.False(result.IsPartial);
        Assert.Equal(2, result.Plans.Count);
        var pro = Assert.Single(result.Plans.Where(plan => plan.PlanHandle == "eshop-pro"));
        Assert.Equal("Plan eshop-pro", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.False(pro.RequireCreditCard);
        Assert.Single(handler.Requests);
        Assert.Contains("per_page=200", handler.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task GetPlansAsync_MarksPartialWhenPageCapReached()
    {
        var items = Enumerable.Range(0, 200)
            .Select(index => ($"plan-{index}", 100L))
            .ToArray();
        var handler = new StubHandler((request, _) => Json(HttpStatusCode.OK, ProductsJson(items)));
        using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.GetPlansAsync();

        Assert.True(result.IsPartial);
        Assert.Equal(2000, result.Plans.Count);
        Assert.Equal(10, handler.Requests.Count);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_AndIsIdempotent()
    {
        string? subscriptionReference = null;
        StubHandler handler = null!;
        handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson(("eshop-pro", 29900)));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return Json(HttpStatusCode.Created, CustomerJson(42, "customer-ref"));
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                subscriptionReference = ReadReferenceFromSubscriptionBody(handler.LastBody);
                return Json(HttpStatusCode.Created, SubscriptionJson(100, subscriptionReference!));
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/100.json")
            {
                return Json(HttpStatusCode.OK, SubscriptionJson(100, subscriptionReference!));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var db = CreateDb();
        var service = CreateService(handler, db);

        var first = await service.SubscribeAsync(UserName, "eshop-pro");
        var second = await service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(first.Created);
        Assert.Equal(100, first.Subscription.SubscriptionId);
        Assert.Equal("eshop-pro", first.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", first.Subscription.PlanName);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal("active", first.Subscription.State);
        Assert.NotNull(first.Subscription.NextBillingDate);

        Assert.False(second.Created);
        Assert.Equal(100, second.Subscription.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json"));
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"));

        var subscriptionBody = handler.Bodies[handler.Requests.FindIndex(
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json")];
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"customer_id\":42", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);

        var customerClaim = Assert.Single(db.MaxioCustomerClaims);
        Assert.Equal(MaxioClaimStatus.Completed, customerClaim.Status);
        Assert.Equal(42, customerClaim.MaxioCustomerId);
        var subscriptionClaim = Assert.Single(db.MaxioSubscriptionClaims);
        Assert.Equal(MaxioClaimStatus.Completed, subscriptionClaim.Status);
        Assert.Equal(100, subscriptionClaim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task SubscribeAsync_WhenCustomerCreateConnectionFails_ReconcilesByReference()
    {
        var lookupCount = 0;
        StubHandler handler = null!;
        handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson(("eshop-pro", 29900)));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                lookupCount++;
                return lookupCount == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, CustomerJson(77, "customer-ref"));
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var reference = ReadReferenceFromSubscriptionBody(handler.LastBody);
                return Json(HttpStatusCode.Created, SubscriptionJson(101, reference));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(101, result.Subscription.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json"));
        Assert.Equal(2, lookupCount);
        var customerClaim = Assert.Single(db.MaxioCustomerClaims);
        Assert.Equal(MaxioClaimStatus.Completed, customerClaim.Status);
        Assert.Equal(77, customerClaim.MaxioCustomerId);
    }

    [Fact]
    public async Task SubscribeAsync_WhenSubscriptionCreateConnectionFails_ReconcilesByReference()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson(("eshop-pro", 29900)));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.OK, CustomerJson(42, "customer-ref"));
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var reference = ReadQueryParameter(request.RequestUri!, "reference");
                return Json(HttpStatusCode.OK, SubscriptionJson(102, reference));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(UserName, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(102, result.Subscription.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"));
        var subscriptionClaim = Assert.Single(db.MaxioSubscriptionClaims);
        Assert.Equal(MaxioClaimStatus.Completed, subscriptionClaim.Status);
        Assert.Equal(102, subscriptionClaim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task SubscribeAsync_WhenReconciliationAlsoFails_MarksClaimUnknown()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson(("eshop-pro", 29900)));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json(HttpStatusCode.OK, CustomerJson(42, "customer-ref"));
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                throw new HttpRequestException("connection reset");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var db = CreateDb();
        var service = CreateService(handler, db);

        await Assert.ThrowsAsync<MaxioOutcomeUnknownException>(
            () => service.SubscribeAsync(UserName, "eshop-pro"));

        var subscriptionClaim = Assert.Single(db.MaxioSubscriptionClaims);
        Assert.Equal(MaxioClaimStatus.Unknown, subscriptionClaim.Status);
        Assert.Null(subscriptionClaim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task SubscribeAsync_WithUnavailablePlan_RejectsBeforeWriting()
    {
        var handler = new StubHandler((request, _) =>
            Json(HttpStatusCode.OK, ProductsJson(("eshop-pro", 29900))));
        using var db = CreateDb();
        var service = CreateService(handler, db);

        await Assert.ThrowsAsync<SubscriptionPlanNotAvailableException>(
            () => service.SubscribeAsync(UserName, "missing-plan"));

        Assert.DoesNotContain(handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Empty(db.MaxioCustomerClaims);
        Assert.Empty(db.MaxioSubscriptionClaims);
    }

    [Fact]
    public async Task InMemoryStore_RejectsDuplicatePrimaryKeyClaim()
    {
        var databaseName = Guid.NewGuid().ToString();
        await using var firstDb = CreateDb(databaseName);
        await using var secondDb = CreateDb(databaseName);
        firstDb.MaxioCustomerClaims.Add(new MaxioCustomerClaim
        {
            Reference = "same-reference",
            Status = MaxioClaimStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await firstDb.SaveChangesAsync();

        secondDb.MaxioCustomerClaims.Add(new MaxioCustomerClaim
        {
            Reference = "same-reference",
            Status = MaxioClaimStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => secondDb.SaveChangesAsync());

        Assert.True(exception is DbUpdateException or ArgumentException);
    }

    private static CatalogContext CreateDb(string? databaseName = null) =>
        new(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString())
            .Options);

    private static MaxioSubscriptionBillingService CreateService(StubHandler handler, CatalogContext db)
    {
        var httpClient = new HttpClient(handler);
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = new RetryOptions { MaxRetries = 0 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var maxioClient = new MaxioAdvancedBillingClient(httpClient, options);

        return new MaxioSubscriptionBillingService(
            maxioClient,
            db,
            new FakeUserLookup(),
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-api-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string ProductsJson(params (string Handle, long Price)[] products) =>
        JsonSerializer.Serialize(products.Select((product, index) => new Dictionary<string, object?>
        {
            ["product"] = new Dictionary<string, object?>
            {
                ["id"] = index + 1,
                ["handle"] = product.Handle,
                ["name"] = $"Plan {product.Handle}",
                ["price_in_cents"] = product.Price,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["require_credit_card"] = false
            }
        }));

    private static string CustomerJson(int id, string reference) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["reference"] = reference,
                ["email"] = UserName,
                ["first_name"] = "demouser",
                ["last_name"] = "User"
            }
        });

    private static string SubscriptionJson(int id, string reference, string handle = "eshop-pro") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["subscription"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["state"] = "active",
                ["product_price_in_cents"] = 29900L,
                ["current_period_ends_at"] = "2027-01-18T00:13:51+00:00",
                ["next_assessment_at"] = "2027-01-18T00:13:51+00:00",
                ["activated_at"] = "2026-12-18T00:13:57+00:00",
                ["reference"] = reference,
                ["product"] = new Dictionary<string, object?>
                {
                    ["id"] = 1,
                    ["handle"] = handle,
                    ["name"] = "Pro Plan",
                    ["price_in_cents"] = 29900L,
                    ["interval"] = 1,
                    ["interval_unit"] = "month"
                }
            }
        });

    private static string ReadReferenceFromSubscriptionBody(string? body)
    {
        using var document = JsonDocument.Parse(body!);
        return document.RootElement
            .GetProperty("subscription")
            .GetProperty("reference")
            .GetString()!;
    }

    private static string ReadQueryParameter(Uri uri, string name)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(pair[0]), name, StringComparison.Ordinal))
            {
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
            }
        }

        return string.Empty;
    }

    private sealed class FakeUserLookup : IUserAccountLookup
    {
        public Task<SubscriberProfile?> FindByUserNameAsync(
            string userName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<SubscriberProfile?>(new SubscriberProfile
            {
                UserName = userName,
                Email = userName,
                FirstName = "demouser",
                LastName = "User"
            });
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string?> Bodies { get; } = [];

        public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Requests.Add(request);
            Bodies.Add(body);
            var response = _responder(request, Requests.Count);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
