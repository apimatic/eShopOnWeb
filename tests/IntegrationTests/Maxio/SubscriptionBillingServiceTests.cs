#nullable enable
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
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Maxio;

public class SubscriptionBillingServiceTests
{
    private const string ProductJson = """
        [
          {
            "product": {
              "id": 1,
              "name": "Pro Plan",
              "handle": "pro-plan",
              "price_in_cents": 29900,
              "interval": 1,
              "interval_unit": "month",
              "product_price_point_handle": "pp-default",
              "default_product_price_point_id": 10
            }
          }
        ]
        """;

    private const string PricePointsJson = """
        {
          "price_points": [
            {
              "id": 10,
              "name": "Default",
              "handle": "pp-default",
              "price_in_cents": 29900,
              "interval": 1,
              "interval_unit": "month",
              "product_id": 1,
              "type": "default"
            }
          ]
        }
        """;

    private const string CustomerJson = """
        {
          "customer": {
            "id": 42,
            "reference": "eshop-user-ref",
            "email": "demouser@microsoft.com",
            "first_name": "demouser",
            "last_name": "Shopper"
          }
        }
        """;

    private const string SubscriptionJson = """
        {
          "subscription": {
            "id": 77,
            "state": "active",
            "product_price_in_cents": 29900,
            "current_period_ends_at": "2027-01-17T12:00:00+00:00",
            "next_assessment_at": "2027-01-17T12:00:00+00:00",
            "reference": "eshop-sub-ref",
            "product_price_point_id": 10,
            "product_price_point_type": "default",
            "product": {
              "id": 1,
              "name": "Pro Plan",
              "handle": "pro-plan",
              "price_in_cents": 29900,
              "interval": 1,
              "interval_unit": "month"
            }
          }
        }
        """;

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_AndReplaysExistingSubscription()
    {
        var customerCreated = false;
        var subscriptionCreated = false;

        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PricePointsJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return customerCreated
                    ? Json(HttpStatusCode.OK, CustomerJson)
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                customerCreated = true;
                return Json(HttpStatusCode.Created, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return subscriptionCreated
                    ? Json(HttpStatusCode.OK, SubscriptionJson)
                    : Json(HttpStatusCode.NotFound, "");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                subscriptionCreated = true;
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var db = CreateContext();
        var service = CreateService(handler, db);

        var first = await service.SubscribeAsync("demouser@microsoft.com", "pro-plan", Guid.NewGuid());
        var second = await service.SubscribeAsync("demouser@microsoft.com", "pro-plan", Guid.NewGuid());

        Assert.True(first.Created);
        Assert.Equal(77, first.Subscription.Id);
        Assert.Equal("pro-plan", first.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", first.Subscription.PlanName);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal("active", first.Subscription.State);
        Assert.NotNull(first.Subscription.NextBillingDate);

        Assert.False(second.Created);
        Assert.Equal(77, second.Subscription.Id);

        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json", StringComparison.Ordinal)));
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json", StringComparison.Ordinal)));

        var subscriptionBody = handler.Bodies.Single(b => b is not null && b.Contains("\"subscription\"", StringComparison.Ordinal));
        Assert.Contains("\"product_handle\":\"pro-plan\"", subscriptionBody);
        Assert.Contains("\"customer_id\":42", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);
        Assert.Contains("\"product_price_point_handle\":\"pp-default\"", subscriptionBody);
    }

    [Fact]
    public async Task Subscribe_WhenConnectionFails_ReconcilesBySubscriptionReference()
    {
        var lookupCount = 0;
        var subscriptionPostCount = 0;

        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PricePointsJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                lookupCount++;
                return lookupCount == 1
                    ? Json(HttpStatusCode.NotFound, "")
                    : Json(HttpStatusCode.OK, SubscriptionJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                subscriptionPostCount++;
                throw new HttpRequestException("connection reset");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var db = CreateContext();
        db.MaxioClaims.Add(new MaxioClaim
        {
            Id = "customer:eshop-user-03563e80f5c66ca727b65f6d4b321923fc4c1ac028d736cfb24331c08ac65f8b",
            Kind = "customer",
            UserReference = "eshop-user-03563e80f5c66ca727b65f6d4b321923fc4c1ac028d736cfb24331c08ac65f8b",
            Reference = "eshop-user-03563e80f5c66ca727b65f6d4b321923fc4c1ac028d736cfb24331c08ac65f8b",
            Status = MaxioClaimStatus.Completed,
            CustomerId = 42,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var service = CreateService(handler, db);
        var result = await service.SubscribeAsync("demouser@microsoft.com", "pro-plan", Guid.NewGuid());

        Assert.False(result.Created);
        Assert.Equal(77, result.Subscription.Id);
        Assert.Equal(2, lookupCount);
        Assert.Equal(1, subscriptionPostCount);
    }

    [Fact]
    public async Task Subscribe_WhenCustomerConnectionFails_ReconcilesByCustomerReference()
    {
        var customerLookupCount = 0;
        var customerPostCount = 0;
        var subscriptionCreated = false;

        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PricePointsJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                customerLookupCount++;
                return customerLookupCount == 1
                    ? Json(HttpStatusCode.NotFound, "{}")
                    : Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                customerPostCount++;
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return subscriptionCreated
                    ? Json(HttpStatusCode.OK, SubscriptionJson)
                    : Json(HttpStatusCode.NotFound, "");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                subscriptionCreated = true;
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var db = CreateContext();
        var service = CreateService(handler, db);
        var result = await service.SubscribeAsync("demouser@microsoft.com", "pro-plan", Guid.NewGuid());

        Assert.True(result.Created);
        Assert.Equal(77, result.Subscription.Id);
        Assert.Equal(2, customerLookupCount);
        Assert.Equal(1, customerPostCount);
    }

    [Fact]
    public async Task Subscribe_ConcurrentDuplicateRequest_OnlyOneSubscriptionIsCreated()
    {
        var subscriptionPostCount = 0;

        var handler = new StubHandler(async (request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PricePointsJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return subscriptionPostCount > 0
                    ? Json(HttpStatusCode.OK, SubscriptionJson)
                    : Json(HttpStatusCode.NotFound, "");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref subscriptionPostCount);
                await Task.Delay(200);
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        using (var seed = new CatalogContext(options))
        {
            seed.MaxioClaims.Add(new MaxioClaim
            {
                Id = "customer:eshop-user-03563e80f5c66ca727b65f6d4b321923fc4c1ac028d736cfb24331c08ac65f8b",
                Kind = "customer",
                UserReference = "eshop-user-03563e80f5c66ca727b65f6d4b321923fc4c1ac028d736cfb24331c08ac65f8b",
                Reference = "eshop-user-03563e80f5c66ca727b65f6d4b321923fc4c1ac028d736cfb24331c08ac65f8b",
                Status = MaxioClaimStatus.Completed,
                CustomerId = 42,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        var service1 = CreateService(handler, db1);
        var service2 = CreateService(handler, db2);

        var task1 = CaptureAsync(() => service1.SubscribeAsync("demouser@microsoft.com", "pro-plan", Guid.NewGuid()));
        var task2 = CaptureAsync(() => service2.SubscribeAsync("demouser@microsoft.com", "pro-plan", Guid.NewGuid()));
        var outcomes = await Task.WhenAll(task1, task2);

        Assert.Equal(1, subscriptionPostCount);
        Assert.Contains(outcomes, o => o.Result is not null);
        Assert.All(outcomes, o =>
        {
            if (o.Exception is not null)
            {
                var billing = Assert.IsType<BillingException>(o.Exception);
                Assert.Equal(409, billing.StatusCode);
            }
            else
            {
                Assert.Equal(77, o.Result!.Subscription.Id);
            }
        });
    }

    [Fact]
    public async Task GetAvailablePlans_MapsProductAndDefaultPricePoint()
    {
        var handler = new StubHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                Assert.Contains("handle%3Atest-family", request.RequestUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
                return Json(HttpStatusCode.OK, ProductJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                Assert.Contains("handle%3Apro-plan", request.RequestUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
                return Json(HttpStatusCode.OK, PricePointsJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var db = CreateContext();
        var service = CreateService(handler, db);

        var result = await service.GetAvailablePlansAsync("demouser@microsoft.com", Guid.NewGuid());

        Assert.False(result.IsPartial);
        var plan = Assert.Single(result.Plans);
        Assert.Equal("pro-plan", plan.PlanHandle);
        Assert.Equal("Pro Plan", plan.Name);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal(299m, plan.Price);
        Assert.Equal(1, plan.Interval);
        Assert.Equal("month", plan.IntervalUnit);
        Assert.Equal("pp-default", plan.PricePointHandle);
    }

    private static CatalogContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static SubscriptionBillingService CreateService(HttpMessageHandler handler, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(10),
            Retry = RetryOptions.Disabled()
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";

        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MaxioAdvancedBillingClient(httpClient, options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test",
            ProductFamilyHandle = "test-family"
        };

        return new SubscriptionBillingService(client, db, settings, NullLogger<SubscriptionBillingService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static async Task<SubscribeAttempt> CaptureAsync(Func<Task<SubscribeResult>> action)
    {
        try
        {
            return new SubscribeAttempt(await action(), null);
        }
        catch (Exception ex)
        {
            return new SubscribeAttempt(null, ex);
        }
    }

    private sealed record SubscribeAttempt(SubscribeResult? Result, Exception? Exception);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _responder;
        private readonly object _gate = new();

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
            : this((request, body) => Task.FromResult(responder(request, body)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public List<CapturedRequest> Requests { get; } = new();

        public List<string?> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            lock (_gate)
            {
                Requests.Add(new CapturedRequest(request.Method, request.RequestUri!.AbsolutePath));
                Bodies.Add(body);
            }

            var response = await _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed record CapturedRequest(HttpMethod Method, string Path);
}
