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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private const string ProductFamily = "test-family";

    private static MaxioSubscriptionBillingService CreateService(
        StubHandler handler,
        CatalogContext db,
        string? productFamily = ProductFamily)
    {
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5)
            });

        var settings = new MaxioBillingSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = productFamily ?? ProductFamily
        };

        return new MaxioSubscriptionBillingService(
            client,
            db,
            Options.Create(settings),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static CatalogContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static string ProductJson(string handle = "eshop-pro", string name = "Pro Plan", long price = 29900)
    {
        return $$"""
        {
          "product": {
            "id": 101,
            "handle": "{{handle}}",
            "name": "{{name}}",
            "description": "{{name}} description",
            "price_in_cents": {{price}},
            "interval": 1,
            "interval_unit": "month",
            "require_credit_card": false,
            "taxable": false
          }
        }
        """;
    }

    private static string SubscriptionJson(int id = 5001, string reference = "eshop-sub-user-1-eshop-pro", long price = 29900)
    {
        return $$"""
        {
          "subscription": {
            "id": {{id}},
            "state": "active",
            "product_price_in_cents": {{price}},
            "current_period_ends_at": "2027-01-17T20:02:20+05:00",
            "next_assessment_at": "2027-01-17T20:02:20+05:00",
            "reference": "{{reference}}",
            "customer": { "id": 55, "email": "demouser@microsoft.com", "reference": "user-1" },
            "product": {
              "id": 101,
              "handle": "eshop-pro",
              "name": "Pro Plan",
              "price_in_cents": {{price}},
              "interval": 1,
              "interval_unit": "month"
            }
          }
        }
        """;
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage NotFound()
    {
        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(string.Empty, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task GetPlansAsync_WalksAllPagesAndMapsPlans()
    {
        var handler = new StubHandler((request, _) =>
        {
            var query = request.RequestUri!.Query;
            if (query.Contains("page=1"))
            {
                var items = Enumerable.Range(1, 200).Select(_ => ProductJson());
                return Json(HttpStatusCode.OK, "[" + string.Join(",", items) + "]");
            }

            return Json(HttpStatusCode.OK, "[" + ProductJson("basic-plan", "Basic Plan", 2900) + "]");
        });
        await using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.NotNull(result.Catalog);
        Assert.Equal(201, result.Catalog!.Plans.Count);
        Assert.False(result.Catalog.Truncated);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("/product_families/handle%3Atest-family/products.json", request.RequestUri!.AbsolutePath);
        });
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionAndReturnsSummary()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductJson() + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.OK, """{ "customer": { "id": 55, "email": "demouser@microsoft.com", "reference": "user-1" } }""");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json"))
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson());
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        await using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(
            "user-1",
            "demouser@microsoft.com",
            "demouser@microsoft.com",
            "eshop-pro",
            Guid.NewGuid(),
            CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.NotNull(result.Subscription);
        Assert.Equal(5001, result.Subscription!.SubscriptionId);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", result.Subscription.PlanName);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(299m, result.Subscription.Price);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(DateTimeOffset.Parse("2027-01-17T20:02:20+05:00"), result.Subscription.NextBillingDate);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));

        var subscriptionBody = handler.Bodies[handler.Requests.FindIndex(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))];
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"customer_id\":55", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);
        Assert.Contains("\"reference\":\"eshop-sub-user-1-eshop-pro\"", subscriptionBody);
    }

    [Fact]
    public async Task SubscribeAsync_DuplicateRequestDoesNotCreateSecondSubscription()
    {
        var subscriptionLookupCount = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductJson() + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.OK, """{ "customer": { "id": 55, "email": "demouser@microsoft.com", "reference": "user-1" } }""");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json"))
            {
                subscriptionLookupCount++;
                return subscriptionLookupCount == 1
                    ? NotFound()
                    : Json(HttpStatusCode.OK, SubscriptionJson());
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson());
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        await using var db = CreateDb();
        var service = CreateService(handler, db);

        var first = await service.SubscribeAsync(
            "user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);
        var second = await service.SubscribeAsync(
            "user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.Null(first.Failure);
        Assert.Null(second.Failure);
        Assert.Equal(first.Subscription!.SubscriptionId, second.Subscription!.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
        Assert.Equal(1, handler.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
    }

    [Fact]
    public async Task SubscribeAsync_DuplicateClaimWhilePendingReturnsConflict()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductJson() + "]");
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        await using var db = CreateDb();
        var now = DateTimeOffset.UtcNow;
        db.MaxioCustomerClaims.Add(new MaxioCustomerClaim
        {
            UserId = "user-1",
            Reference = "user-1",
            MaxioCustomerId = 55,
            Status = MaxioClaimStatus.Completed,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            UserId = "user-1",
            PlanHandle = "eshop-pro",
            Reference = "eshop-sub-user-1-eshop-pro",
            Status = MaxioClaimStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(
            "user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.NotNull(result.Failure);
        Assert.Equal(BillingFailureKind.Conflict, result.Failure!.Kind);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubscribeAsync_AmbiguousSubscriptionWriteReconcilesByReference()
    {
        var subscriptionLookupCount = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductJson() + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.OK, """{ "customer": { "id": 55, "email": "demouser@microsoft.com", "reference": "user-1" } }""");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json"))
            {
                subscriptionLookupCount++;
                return subscriptionLookupCount == 1
                    ? NotFound()
                    : Json(HttpStatusCode.OK, SubscriptionJson());
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                throw new HttpRequestException("connection reset after send");
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        await using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(
            "user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Equal(5001, result.Subscription!.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
        Assert.Equal(2, subscriptionLookupCount);
    }

    [Fact]
    public async Task SubscribeAsync_AmbiguousCustomerWriteReconcilesByReference()
    {
        var customerLookupCount = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductJson() + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                customerLookupCount++;
                return customerLookupCount == 1
                    ? NotFound()
                    : Json(HttpStatusCode.OK, """{ "customer": { "id": 55, "email": "demouser@microsoft.com", "reference": "user-1" } }""");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset after send");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json"))
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson());
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        await using var db = CreateDb();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(
            "user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Equal(5001, result.Subscription!.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
        Assert.Equal(2, customerLookupCount);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ListsSubscriptionsForCustomer()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/55/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, "[" + SubscriptionJson() + "]");
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        await using var db = CreateDb();
        var now = DateTimeOffset.UtcNow;
        db.MaxioCustomerClaims.Add(new MaxioCustomerClaim
        {
            UserId = "user-1",
            Reference = "user-1",
            MaxioCustomerId = 55,
            Status = MaxioClaimStatus.Completed,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        var service = CreateService(handler, db);

        var result = await service.GetMySubscriptionsAsync("user-1", Guid.NewGuid(), CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Single(result.Subscriptions!);
        Assert.Equal(5001, result.Subscriptions![0].SubscriptionId);
        Assert.Equal("eshop-pro", result.Subscriptions[0].PlanHandle);
        Assert.Equal("active", result.Subscriptions[0].State);
        Assert.Equal(1, handler.Requests.Count);
    }

    [Fact]
    public void SettingsValidation_RejectsMissingCredentialsAndNamesKey()
    {
        var settings = new MaxioBillingSettings
        {
            ApiKey = "",
            Subdomain = "site",
            ProductFamilyHandle = "family"
        };

        var ex = Assert.Throws<InvalidOperationException>(() => MaxioBillingSettings.Validate(settings));
        Assert.Contains("Maxio:ApiKey", ex.Message);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Requests.Add(request);
            Bodies.Add(body);
            var response = _responder(request, body);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
