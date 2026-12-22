using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

/// <summary>
/// Contract-level tests for the Maxio billing integration. The HTTP layer is faked with
/// canned Maxio-shaped payloads (envelopes {"product": ...} / {"subscription": ...},
/// bare arrays for lists, {"errors": [...]} for failures), so the tests pin the exact
/// request/response behavior the service relies on.
/// </summary>
public class MaxioSubscriptionBillingServiceTests
{
    private const string UserKey = "demouser@microsoft.com";

    private const string ProductJson = """
        {"product":{"id":7130995,"name":"Pro Plan","handle":"eshop-pro","description":null,
        "price_in_cents":29900,"interval":1,"interval_unit":"month","trial_interval":null,
        "archived_at":null,"request_credit_card":true,"require_credit_card":false,
        "product_family":{"id":3026729,"name":"eShopSubscribe","handle":"eshop-subscribe"}}}
        """;

    private static string SubscriptionJson(long id, string state, string productHandle = "eshop-pro") =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\"," +
        "\"reference\":\"eshopweb-sub:" + UserKey + ":" + productHandle + "\"," +
        "\"product_price_in_cents\":29900,\"currency\":\"USD\"," +
        "\"created_at\":\"2026-12-22T13:05:35+05:00\"," +
        "\"next_assessment_at\":\"2027-01-22T13:05:35+05:00\"," +
        "\"current_period_ends_at\":\"2027-01-22T13:05:35+05:00\"," +
        "\"customer\":{\"id\":555,\"reference\":\"eshopweb:" + UserKey + "\"}," +
        "\"product\":{\"id\":7130995,\"handle\":\"" + productHandle + "\",\"name\":\"Pro Plan\",\"interval_unit\":\"month\"}}}";

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(request);
            RequestBodies.Add(body);
            return _responder(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
        => new(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (MaxioSubscriptionBillingService Service, FakeHandler Handler) CreateService(
        Func<HttpRequestMessage, string, HttpResponseMessage> responder)
    {
        var handler = new FakeHandler(responder);
        var httpClient = new HttpClient(handler);
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        });
        var client = new MaxioClient(httpClient, options, NullLogger<MaxioClient>.Instance);
        var service = new MaxioSubscriptionBillingService(client, options, NullLogger<MaxioSubscriptionBillingService>.Instance);
        return (service, handler);
    }

    private static string PathOf(HttpRequestMessage request) => request.RequestUri!.AbsolutePath + request.RequestUri.Query;

    // ------------------------------------------------------------------
    // Plan listing
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetSubscriptionPlans_MapsProducts_SkipsArchived()
    {
        var (service, _) = CreateService((request, _) =>
        {
            if (PathOf(request).Contains("/products.json"))
            {
                return Json("""
                    [{"product":{"id":7130995,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,
                      "interval":1,"interval_unit":"month","archived_at":null,
                      "product_family":{"id":3026729,"handle":"eshop-subscribe"}}},
                     {"product":{"id":111,"name":"Old Plan","handle":"old-plan","price_in_cents":100,
                      "interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00+00:00",
                      "product_family":{"id":3026729,"handle":"eshop-subscribe"}}}]
                    """);
            }
            return Json("[]");
        });

        var plans = await service.GetSubscriptionPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal(7130995, plan.Id);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal("Pro Plan", plan.Name);
        Assert.Equal(299.00m, plan.Price);
        Assert.Null(plan.CurrencyCode); // Maxio keeps currency at site level
        Assert.Equal("month", plan.IntervalUnit);
        Assert.Equal(1, plan.IntervalCount);
        Assert.Null(plan.TrialPeriodDays);
        Assert.Equal("eshop-subscribe", plan.ProductFamilyHandle);
    }

    [Fact]
    public async Task GetSubscriptionPlans_QueriesConfiguredProductFamily()
    {
        var (service, handler) = CreateService((request, _) =>
        {
            if (PathOf(request).Contains("/products.json"))
            {
                return Json("[]");
            }
            return Json("[]");
        });

        await service.GetSubscriptionPlansAsync();

        Assert.Contains(handler.Requests, r => PathOf(r).StartsWith("/product_families/handle:eshop-subscribe/products.json"));
    }

    // ------------------------------------------------------------------
    // Subscribe: happy path
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_WhenNewUser()
    {
        var (service, handler) = CreateService((request, body) =>
        {
            var path = PathOf(request);
            if (request.Method == HttpMethod.Get && path.StartsWith("/products/handle/eshop-pro.json"))
            {
                return Json(ProductJson);
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/lookup.json"))
            {
                return Json("", HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return Json("""{"customer":{"id":555,"reference":"eshopweb:demouser@microsoft.com"}}""");
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/555/subscriptions.json"))
            {
                return Json("[]");
            }
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return Json(SubscriptionJson(95840600, "active"), HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        });

        var subscription = await service.SubscribeAsync(UserKey, planHandle: "eshop-pro");

        Assert.Equal(95840600, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(555, subscription.CustomerId);
        Assert.Equal(7130995, subscription.PlanId);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal(299.00m, subscription.Price);
        Assert.Equal("USD", subscription.CurrencyCode);
        Assert.Equal("month", subscription.IntervalUnit);
        Assert.NotNull(subscription.CreatedAt);
        Assert.NotNull(subscription.NextBillingDate);

        var customerPost = Assert.Single(handler.RequestBodies
            .Select((b, i) => (b, request: handler.Requests[i]))
            .Where(x => x.request.Method == HttpMethod.Post && x.request.RequestUri!.AbsolutePath == "/customers.json")
            .Select(x => x.b));
        using var customerJson = JsonDocument.Parse(customerPost);
        Assert.Equal("eshopweb:demouser@microsoft.com", customerJson.RootElement.GetProperty("customer").GetProperty("reference").ToString());
        Assert.Equal("demouser@microsoft.com", customerJson.RootElement.GetProperty("customer").GetProperty("email").ToString());
        Assert.Equal("eshopweb-cust:demouser@microsoft.com", customerJson.RootElement.GetProperty("uniqueness_token").ToString());

        var subscriptionPost = Assert.Single(handler.RequestBodies
            .Select((b, i) => (b, request: handler.Requests[i]))
            .Where(x => x.request.Method == HttpMethod.Post && x.request.RequestUri!.AbsolutePath == "/subscriptions.json")
            .Select(x => x.b));
        using var subscriptionJson = JsonDocument.Parse(subscriptionPost);
        var subscriptionBody = subscriptionJson.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", subscriptionBody.GetProperty("product_handle").ToString());
        Assert.Equal(555, subscriptionBody.GetProperty("customer_id").GetInt64());
        Assert.Equal("eshopweb-sub:demouser@microsoft.com:eshop-pro", subscriptionBody.GetProperty("reference").ToString());
        Assert.False(subscriptionBody.TryGetProperty("payment_collection_method", out _));
        Assert.Equal("eshopweb-subt:demouser@microsoft.com:eshop-pro", subscriptionJson.RootElement.GetProperty("uniqueness_token").ToString());
    }

    // ------------------------------------------------------------------
    // Subscribe: idempotency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_ReturnsExistingSubscription_WithoutCreating()
    {
        var (service, handler) = CreateService((request, _) =>
        {
            var path = PathOf(request);
            if (path.StartsWith("/products/handle/"))
            {
                return Json(ProductJson);
            }
            if (path.StartsWith("/customers/lookup.json"))
            {
                return Json("""{"customer":{"id":555}}""");
            }
            if (path.StartsWith("/customers/555/subscriptions.json"))
            {
                return Json($"[{SubscriptionJson(95840600, "active")}]");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                throw new InvalidOperationException("A duplicate subscription POST must not happen.");
            }
            return Json("[]");
        });

        var subscription = await service.SubscribeAsync(UserKey, planHandle: "eshop-pro");

        Assert.Equal(95840600, subscription.Id);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json");
    }

    [Fact]
    public async Task Subscribe_CreatesNewSubscription_WhenExistingOneIsCanceled()
    {
        var postCount = 0;
        var (service, _) = CreateService((request, _) =>
        {
            var path = PathOf(request);
            if (path.StartsWith("/products/handle/"))
            {
                return Json(ProductJson);
            }
            if (path.StartsWith("/customers/lookup.json"))
            {
                return Json("""{"customer":{"id":555}}""");
            }
            if (path.StartsWith("/customers/555/subscriptions.json"))
            {
                return Json($"[{SubscriptionJson(95840600, "canceled")}]");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                postCount++;
                return Json(SubscriptionJson(95840601, "active"), HttpStatusCode.Created);
            }
            return Json("[]");
        });

        var subscription = await service.SubscribeAsync(UserKey, planHandle: "eshop-pro");

        Assert.Equal(1, postCount);
        Assert.Equal(95840601, subscription.Id);
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingSubscription_WhenCreateHitsDuplicateToken()
    {
        var listCount = 0;
        var (service, _) = CreateService((request, _) =>
        {
            var path = PathOf(request);
            if (path.StartsWith("/products/handle/"))
            {
                return Json(ProductJson);
            }
            if (path.StartsWith("/customers/lookup.json"))
            {
                return Json("""{"customer":{"id":555}}""");
            }
            if (path.StartsWith("/customers/555/subscriptions.json"))
            {
                // First listing (pre-check): empty. Second listing (after 409): the
                // subscription a concurrent/previous request created.
                listCount++;
                return Json(listCount == 1 ? "[]" : $"[{SubscriptionJson(95840600, "active")}]");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                return Json("""{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""", HttpStatusCode.Conflict);
            }
            return Json("[]");
        });

        var subscription = await service.SubscribeAsync(UserKey, planHandle: "eshop-pro");

        Assert.Equal(95840600, subscription.Id);
    }

    // ------------------------------------------------------------------
    // Subscribe: payment-method fallback
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_RetriesWithRemittance_WhenPaymentMethodRequired()
    {
        var postBodies = new List<string>();
        var (service, _) = CreateService((request, body) =>
        {
            var path = PathOf(request);
            if (path.StartsWith("/products/handle/"))
            {
                return Json(ProductJson);
            }
            if (path.StartsWith("/customers/lookup.json"))
            {
                return Json("""{"customer":{"id":555}}""");
            }
            if (path.StartsWith("/customers/555/subscriptions.json"))
            {
                return Json("[]");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                postBodies.Add(body);
                if (postBodies.Count == 1)
                {
                    // Maxio rejects signup without a card when a payment method is required.
                    return Json("""{"errors":["No payment method was on file for the $299.00 balance"]}""", HttpStatusCode.UnprocessableEntity);
                }
                return Json(SubscriptionJson(95840602, "active"), HttpStatusCode.Created);
            }
            return Json("[]");
        });

        var subscription = await service.SubscribeAsync(UserKey, planHandle: "eshop-pro");

        Assert.Equal(95840602, subscription.Id);
        Assert.Equal(2, postBodies.Count);
        using var retryJson = JsonDocument.Parse(postBodies[1]);
        Assert.Equal("remittance", retryJson.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").ToString());
        Assert.Equal("eshopweb-subt:demouser@microsoft.com:eshop-pro:remittance", retryJson.RootElement.GetProperty("uniqueness_token").ToString());
    }

    // ------------------------------------------------------------------
    // Failures
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_ThrowsPlanNotFound_ForUnknownHandle()
    {
        var (service, _) = CreateService((request, _) =>
        {
            if (PathOf(request).StartsWith("/products/handle/"))
            {
                return Json("", HttpStatusCode.NotFound);
            }
            return Json("[]");
        });

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(UserKey, planHandle: "does-not-exist"));
    }

    [Fact]
    public async Task Subscribe_Throws_WhenPlanIdAndHandleBothMissing()
    {
        var (service, _) = CreateService((_, _) => Json("[]"));

        await Assert.ThrowsAsync<ArgumentException>(() => service.SubscribeAsync(UserKey));
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenCustomerUnknown()
    {
        var (service, handler) = CreateService((request, _) =>
        {
            if (PathOf(request).StartsWith("/customers/lookup.json"))
            {
                return Json("", HttpStatusCode.NotFound);
            }
            throw new InvalidOperationException($"Unexpected request: {PathOf(request)}");
        });

        var subscriptions = await service.GetSubscriptionsAsync(UserKey);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetSubscriptions_MapsAllStates()
    {
        var (service, _) = CreateService((request, _) =>
        {
            var path = PathOf(request);
            if (path.StartsWith("/customers/lookup.json"))
            {
                return Json("""{"customer":{"id":555}}""");
            }
            if (path.StartsWith("/customers/555/subscriptions.json"))
            {
                return Json($"[{SubscriptionJson(1, "active")},{SubscriptionJson(2, "canceled", "basic-plan")}]");
            }
            return Json("[]");
        });

        var subscriptions = await service.GetSubscriptionsAsync(UserKey);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("canceled", subscriptions[1].State);
    }

    // ------------------------------------------------------------------
    // Options
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveBaseUri_PrefersBaseUrlOverride()
    {
        var withSlash = new MaxioOptions { BaseUrl = "https://gateway.example.com/maxio/" };
        Assert.Equal("https://gateway.example.com/maxio/", withSlash.ResolveBaseUri().ToString());

        var withoutSlash = new MaxioOptions { BaseUrl = "https://gateway.example.com/maxio" };
        Assert.Equal("https://gateway.example.com/maxio/", withoutSlash.ResolveBaseUri().ToString());
    }

    [Fact]
    public void ResolveBaseUri_DerivesFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "cp-exp-2" };
        Assert.Equal("https://cp-exp-2.chargify.com/", options.ResolveBaseUri().ToString());
    }

    [Fact]
    public void ResolveBaseUri_ThrowsWhenUnconfigured()
    {
        Assert.Throws<InvalidOperationException>(() => new MaxioOptions().ResolveBaseUri());
    }
}