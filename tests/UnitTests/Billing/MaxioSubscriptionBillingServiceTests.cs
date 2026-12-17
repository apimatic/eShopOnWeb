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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private const string PlanJson = """
        {"product":{"id":1,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month","archived_at":null,"require_credit_card":false}}
        """;
    private const string CustomerJson = """
        {"customer":{"id":123,"reference":"eshop-user:user-1","email":"user@example.com"}}
        """;
    private const string SubscriptionJson = """
        {"subscription":{"id":456,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-17T20:36:41+05:00","reference":"eshop-sub:user-1","product":{"id":1,"name":"Pro Plan","handle":"eshop-pro"},"customer":{"id":123}}}
        """;

    [Fact]
    public async Task GetPlansAsync_MapsNonArchivedPlansAndSkipsArchived()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Contains("/product_families/", request.RequestUri!.AbsolutePath);
            Assert.Contains("per_page=200", request.RequestUri.Query);
            return Json(HttpStatusCode.OK, """
                [
                  {"product":{"id":1,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month","archived_at":null}},
                  {"product":{"id":2,"name":"Old Plan","handle":"old-plan","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00Z"}}
                ]
                """);
        });

        var service = CreateService(handler, "plans-basic");
        var catalog = await service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        var plan = Assert.Single(catalog.Plans);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal("Pro Plan", plan.Name);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal(299m, plan.Price);
        Assert.Equal(1, plan.Interval);
        Assert.Equal("month", plan.IntervalUnit);
        Assert.False(catalog.Truncated);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetPlansAsync_MarksCatalogTruncatedWhenPageCapIsReached()
    {
        var handler = new StubHandler(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var page = int.Parse(query["page"] ?? "1");
            var items = string.Join(",", Enumerable.Range(1, 200).Select(i =>
            {
                var n = ((page - 1) * 200) + i;
                return "{\"product\":{\"id\":" + n + ",\"name\":\"Plan " + n + "\",\"handle\":\"plan-" + n + "\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}";
            }));
            return Json(HttpStatusCode.OK, "[" + items + "]");
        });
        var service = CreateService(handler, "plans-truncated");

        var catalog = await service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.True(catalog.Truncated);
        Assert.Equal(2000, catalog.Plans.Count);
        Assert.Equal(10, handler.Requests.Count);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionOnceAcrossSequentialCalls()
    {
        var dbName = "sub-sequential-" + Guid.NewGuid();
        var handler = new StubHandler(request =>
        {
            if (IsProductFamilyRequest(request))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (IsCreateCustomer(request))
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsCreateSubscription(request))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var first = await CreateService(handler, dbName).SubscribeAsync("user-1", "user@example.com", "user@example.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);
        var second = await CreateService(handler, dbName).SubscribeAsync("user-1", "user@example.com", "user@example.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.False(first.AlreadySubscribed);
        Assert.Equal(456, first.Subscription.Id);
        Assert.Equal("active", first.Subscription.State);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal(DateTimeOffset.Parse("2027-01-17T20:36:41+05:00"), first.Subscription.NextBillingAt);
        Assert.True(second.AlreadySubscribed);
        Assert.Equal(456, second.Subscription.Id);

        Assert.Single(handler.Requests, IsCreateCustomer);
        Assert.Single(handler.Requests, IsCreateSubscription);
        var createSubscriptionBody = handler.Bodies[handler.Requests.FindIndex(IsCreateSubscription)];
        Assert.Contains("\"product_handle\":\"eshop-pro\"", createSubscriptionBody);
        Assert.Contains("\"customer_id\":123", createSubscriptionBody);
        Assert.Contains("\"reference\":\"eshop-sub:user-1\"", createSubscriptionBody);
        var createCustomerBody = handler.Bodies[handler.Requests.FindIndex(IsCreateCustomer)];
        Assert.Contains("\"reference\":\"eshop-user:user-1\"", createCustomerBody);
    }

    [Fact]
    public async Task SubscribeAsync_ConcurrentDoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var dbName = "sub-concurrent-" + Guid.NewGuid();
        var createCustomerCount = 0;
        var createSubscriptionCount = 0;
        var handler = new StubHandler(request =>
        {
            if (IsProductFamilyRequest(request))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (IsCreateCustomer(request))
            {
                Interlocked.Increment(ref createCustomerCount);
                Thread.Sleep(50);
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsCreateSubscription(request))
            {
                Interlocked.Increment(ref createSubscriptionCount);
                Thread.Sleep(150);
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var calls = Enumerable.Range(0, 2)
            .Select(_ => CreateService(handler, dbName).SubscribeAsync("user-1", "user@example.com", "user@example.com", null, Guid.NewGuid(), CancellationToken.None))
            .ToArray();

        var results = await Task.WhenAll(calls);

        Assert.Equal(1, createCustomerCount);
        Assert.Equal(1, createSubscriptionCount);
        Assert.All(results, r => Assert.Equal(456, r.Subscription.Id));
        Assert.Contains(results, r => !r.AlreadySubscribed);
    }

    [Fact]
    public async Task SubscribeAsync_SettlesUnknownSubscriptionOutcomeByReferenceLookup()
    {
        var handler = new StubHandler(request =>
        {
            if (IsProductFamilyRequest(request))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (IsCreateCustomer(request))
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsCreateSubscription(request))
            {
                throw new HttpRequestException("connection reset");
            }

            if (IsFindSubscription(request))
            {
                Assert.Contains("reference=eshop-sub%3Auser-1", request.RequestUri!.Query);
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var dbName = "sub-unknown-" + Guid.NewGuid();
        var result = await CreateService(handler, dbName).SubscribeAsync("user-1", "user@example.com", "user@example.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(456, result.Subscription.Id);
        Assert.False(result.AlreadySubscribed);
        Assert.Single(handler.Requests, IsCreateSubscription);
        Assert.Single(handler.Requests, IsFindSubscription);
    }

    [Fact]
    public async Task SubscribeAsync_SettlesUnknownCustomerOutcomeByReferenceLookup()
    {
        var handler = new StubHandler(request =>
        {
            if (IsProductFamilyRequest(request))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (IsCreateCustomer(request))
            {
                throw new HttpRequestException("connection reset");
            }

            if (IsReadCustomer(request))
            {
                Assert.Contains("reference=eshop-user%3Auser-1", request.RequestUri!.Query);
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsCreateSubscription(request))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var dbName = "customer-unknown-" + Guid.NewGuid();
        var result = await CreateService(handler, dbName).SubscribeAsync("user-1", "user@example.com", "user@example.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(456, result.Subscription.Id);
        Assert.Single(handler.Requests, IsCreateCustomer);
        Assert.Single(handler.Requests, IsReadCustomer);
        Assert.Single(handler.Requests, IsCreateSubscription);
    }

    [Fact]
    public async Task SubscribeAsync_ProviderValidationErrorMapsTo422AndReleasesClaim()
    {
        var dbName = "sub-validation-" + Guid.NewGuid();
        var handler = new StubHandler(request =>
        {
            if (IsProductFamilyRequest(request))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (IsCreateCustomer(request))
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsCreateSubscription(request))
            {
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() =>
            CreateService(handler, dbName).SubscribeAsync("user-1", "user@example.com", "user@example.com", "eshop-pro", Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(422, ex.StatusCode);
        Assert.Equal(SubscriptionBillingFailureKind.ProviderRejected, ex.Kind);
        Assert.Contains("No payment method was on file", ex.Message);

        using var db = CreateContext(dbName);
        Assert.Null(await db.MaxioSubscriptionSignups.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == "user-1"));
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_WithoutCustomerLinkReturnsEmptyWithoutSdkCall()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("no SDK call expected"));
        var result = await CreateService(handler, "my-none-" + Guid.NewGuid()).GetMySubscriptionsAsync("user-1", Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ReturnsSubscriptionsForLinkedCustomer()
    {
        var dbName = "my-subs-" + Guid.NewGuid();
        using (var db = CreateContext(dbName))
        {
            db.MaxioCustomerLinks.Add(new MaxioCustomerLink
            {
                UserId = "user-1",
                CustomerReference = "eshop-user:user-1",
                MaxioCustomerId = 123,
                Status = MaxioClaimStatus.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/customers/123/subscriptions.json", request.RequestUri!.AbsolutePath);
            return Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
        });

        var result = await CreateService(handler, dbName).GetMySubscriptionsAsync("user-1", Guid.NewGuid(), CancellationToken.None);

        var subscription = Assert.Single(result);
        Assert.Equal(456, subscription.Id);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal("Pro Plan", subscription.PlanName);
        Assert.Equal("active", subscription.State);
        Assert.Equal(29900, subscription.PriceInCents);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ProviderNotFoundReturnsEmpty()
    {
        var dbName = "my-subs-404-" + Guid.NewGuid();
        using (var db = CreateContext(dbName))
        {
            db.MaxioCustomerLinks.Add(new MaxioCustomerLink
            {
                UserId = "user-1",
                CustomerReference = "eshop-user:user-1",
                MaxioCustomerId = 123,
                Status = MaxioClaimStatus.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound, """{"error":"not found"}"""));
        var result = await CreateService(handler, dbName).GetMySubscriptionsAsync("user-1", Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(result);
    }

    private static bool IsProductFamilyRequest(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/product_families/");

    private static bool IsCreateCustomer(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json", StringComparison.Ordinal);

    private static bool IsReadCustomer(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json", StringComparison.Ordinal);

    private static bool IsCreateSubscription(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal);

    private static bool IsFindSubscription(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal);

    private static MaxioSubscriptionBillingService CreateService(HttpMessageHandler handler, string dbName)
    {
        var clientOptions = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        clientOptions.Server.Production.Us.BaseUrl = "https://maxio.test";

        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, clientOptions);
        var db = CreateContext(dbName);
        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        });

        return new MaxioSubscriptionBillingService(db, client, settings, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static CatalogContext CreateContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var context = new CatalogContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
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
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
