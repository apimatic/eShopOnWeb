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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private const string User = "test@example.com";
    private const string CustomerReference = "eshop:test@example.com";
    private const string SubscriptionReference = "eshop:test@example.com:subscription";

    [Fact]
    public async Task GetPlans_PaginatesAndMarksTruncatedAtPageCap()
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, ProductsPageJson(200));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var result = await service.GetPlansAsync(CancellationToken.None);

        Assert.True(result.Truncated);
        Assert.Equal(2000, result.Plans.Count);
        Assert.Equal(10, handler.Requests.Count);
    }

    [Fact]
    public async Task Subscribe_SecondCallReturnsExistingWithoutSecondProviderWrite()
    {
        var subscriptionLookupCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, ProductsPageJson(1));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.OK, CustomerJson());
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                subscriptionLookupCalls++;
                return subscriptionLookupCalls == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, SubscriptionJson());
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var first = await service.SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        var second = await service.SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
        Assert.Equal(1, await db.MaxioCustomerClaims.CountAsync());
        Assert.Equal(1, await db.MaxioSubscriptionClaims.CountAsync());
    }

    [Fact]
    public async Task CreateCustomer_422DuplicateReference_ReconcilesExistingCustomer()
    {
        var lookupCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, ProductsPageJson(1));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                lookupCalls++;
                return lookupCalls == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, CustomerJson());
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["reference has already been taken"]}""");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.True(result.Created);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
        var createSubscriptionBody = handler.Bodies.Single(b => b is not null && b.Contains("\"customer_id\""));
        Assert.Contains("\"customer_id\":55", createSubscriptionBody);
    }

    [Fact]
    public async Task CreateSubscription_ConnectionFailureAfterProviderActed_Reconciles()
    {
        var subscriptionLookupCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, ProductsPageJson(1));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.OK, CustomerJson());
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                subscriptionLookupCalls++;
                return subscriptionLookupCalls == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, SubscriptionJson());
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                throw new HttpRequestException("connection reset after the provider accepted the request");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var result = await service.SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.False(result.Created);
        Assert.Equal(123, result.Subscription.Id);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
        Assert.Equal(2, subscriptionLookupCalls);
        var claim = await db.MaxioSubscriptionClaims.SingleAsync();
        Assert.Equal("Completed", claim.Status);
        Assert.Equal(123, claim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task GetPlans_UnreadableSuccessBody_ThrowsProviderException()
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[{}]");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var exception = await Assert.ThrowsAsync<BillingProviderException>(
            () => service.GetPlansAsync(CancellationToken.None));

        Assert.Equal(200, exception.ProviderStatusCode);
        Assert.Equal("Subscription billing returned an unreadable response.", exception.Message);
    }

    [Fact]
    public async Task GetMySubscriptions_NoCustomer_ReturnsEmpty()
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var subscriptions = await service.GetMySubscriptionsAsync(User, CancellationToken.None);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetMySubscriptions_ListsCustomerSubscriptions()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.OK, CustomerJson());
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/55/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, $"[{SubscriptionJson()}]");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = CreateContext();
        var service = CreateService(handler, db);

        var subscriptions = await service.GetMySubscriptionsAsync(User, CancellationToken.None);

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(123, subscription.Id);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("active", subscription.State);
        Assert.NotNull(subscription.NextBillingDate);
    }

    private static MaxioSubscriptionBillingService CreateService(StubHandler handler, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 0 },
            Timeout = TimeSpan.FromSeconds(5)
        };
        options.Server.Production.Us.Site = "test-site";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        return new MaxioSubscriptionBillingService(
            client,
            db,
            new MaxioOptions
            {
                ApiKey = "test-api-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            },
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static CatalogContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase($"billing-tests-{Guid.NewGuid()}")
            .Options;
        return new CatalogContext(options);
    }

    private static string ProductsPageJson(int count)
    {
        var items = Enumerable.Range(1, count).Select(i =>
            $$"""{"product":{"id":{{i}},"name":"Plan {{i}}","handle":"{{(i == 1 ? "eshop-pro" : $"plan-{i}")}}","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}}""");
        return $"[{string.Join(",", items)}]";
    }

    private static string CustomerJson(int id = 55, string reference = CustomerReference) =>
        $$"""{"customer":{"id":{{id}},"reference":"{{reference}}","email":"test@example.com","first_name":"test","last_name":"Customer"}}""";

    private static string SubscriptionJson(
        int id = 123,
        string handle = "eshop-pro",
        string reference = SubscriptionReference,
        string state = "active") =>
        $$"""{"subscription":{"id":{{id}},"state":"{{state}}","product_price_in_cents":29900,"current_period_ends_at":"2026-12-18T00:00:00Z","next_assessment_at":"2026-12-18T00:00:00Z","reference":"{{reference}}","product":{"id":2,"name":"Pro Plan","handle":"{{handle}}","price_in_cents":29900,"interval":1,"interval_unit":"month"},"customer":{"id":55}}}""";

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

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
            Bodies.Add(request.Content is null
                ? null
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
