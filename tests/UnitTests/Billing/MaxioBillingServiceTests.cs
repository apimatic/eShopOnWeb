using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioBillingServiceTests
{
    private static readonly object ProductPro = new
    {
        id = 7126957,
        handle = "eshop-pro",
        name = "Pro Plan",
        price_in_cents = 29900,
        interval = 1,
        interval_unit = "month"
    };

    private static string CustomerJson =>
        JsonSerializer.Serialize(new
        {
            customer = new
            {
                id = 101,
                reference = "user-1",
                email = "demouser@microsoft.com",
                first_name = "demouser",
                last_name = "microsoft"
            }
        });

    private static string SubscriptionJson(int id, string state, string reference) =>
        JsonSerializer.Serialize(new
        {
            subscription = new
            {
                id,
                reference,
                state,
                product_price_in_cents = 29900,
                current_period_ends_at = "2027-01-22T00:00:00Z",
                next_assessment_at = "2027-01-22T00:00:00Z",
                created_at = "2026-12-22T00:00:00Z",
                activated_at = "2026-12-22T00:00:00Z",
                cancel_at_end_of_period = false,
                product = ProductPro
            }
        });

    // The Billing API products endpoint returns a bare JSON array of {"product": {...}} items.
    private static string ProductListJson =>
        JsonSerializer.Serialize(new object[]
        {
            new
            {
                product = new
                {
                    id = 7126957,
                    handle = "eshop-pro",
                    name = "Pro Plan",
                    description = "Pro",
                    price_in_cents = 29900,
                    interval = 1,
                    interval_unit = "month",
                    initial_charge_in_cents = 0,
                    require_credit_card = false,
                    taxable = false,
                    archived_at = (string?)null
                }
            },
            new
            {
                product = new
                {
                    id = 7126958,
                    handle = "basic-plan",
                    name = "Basic Plan",
                    price_in_cents = 2900,
                    interval = 1,
                    interval_unit = "month",
                    require_credit_card = false,
                    taxable = false,
                    archived_at = (string?)null
                }
            },
            new
            {
                product = new
                {
                    id = 7126959,
                    handle = "old-plan",
                    name = "Old Plan",
                    price_in_cents = 1000,
                    interval = 1,
                    interval_unit = "month",
                    archived_at = "2026-01-01T00:00:00Z"
                }
            }
        });

    private static string SubscriptionListJson(int customerId) =>
        JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new
                {
                    subscription = new
                    {
                        id = 501,
                        reference = "user-1:eshop-pro",
                        state = "active",
                        product_price_in_cents = 29900,
                        current_period_ends_at = "2027-01-22T00:00:00Z",
                        created_at = "2026-12-22T00:00:00Z",
                        product = ProductPro
                    }
                }
            }
        });

    private static (MaxioBillingService Service, StubMaxioHandler Handler) CreateService(MaxioOptions? options = null)
    {
        var handler = new StubMaxioHandler();
        var httpClient = new HttpClient(handler);
        var maxioOptions = Options.Create(options ?? new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        });
        var apiClient = new MaxioApiClient(httpClient, maxioOptions, NullLogger<MaxioApiClient>.Instance);
        var siteDirectory = new MaxioSiteDirectory(apiClient, NullLogger<MaxioSiteDirectory>.Instance);
        var service = new MaxioBillingService(apiClient, siteDirectory, maxioOptions, NullLogger<MaxioBillingService>.Instance);
        return (service, handler);
    }

    /// <summary>
    /// Wraps a responder so GET site.json returns a canned site profile before delegating.
    /// </summary>
    private static Func<HttpMethod, string, string?, HttpResponseMessage> WithSite(
        Func<HttpMethod, string, string?, HttpResponseMessage> inner,
        bool relationshipInvoicing = true) =>
        (method, path, body) => path == "/site.json"
            ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { site = new { relationship_invoicing_enabled = relationshipInvoicing } }))
            : inner(method, path, body);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    [Fact]
    public async Task GetSubscriptionPlansAsync_MapsPlansAndSkipsArchived()
    {
        var (service, handler) = CreateService();
        handler.Responder = (method, path, _) =>
            path.StartsWith("/product_families/") ? Json(HttpStatusCode.OK, ProductListJson) : NotFound();

        var plans = await service.GetSubscriptionPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal("Pro Plan", plans[0].Name);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal("month", plans[0].IntervalUnit);
        Assert.Equal("basic-plan", plans[1].Handle);
        Assert.DoesNotContain(plans, p => p.Handle == "old-plan");

        var request = Assert.Single(handler.Requests);
        Assert.Contains("handle:eshop-subscribe", request.Path);
    }

    [Fact]
    public async Task GetSubscriptionPlansAsync_AcceptsItemsEnvelopeShape()
    {
        var (service, handler) = CreateService();
        var envelope = JsonSerializer.Serialize(new { items = new object[] { new { product = new { id = 1, handle = "eshop-pro", name = "Pro Plan", price_in_cents = 29900, interval = 1, interval_unit = "month" } } } });
        handler.Responder = (method, path, _) =>
            path.StartsWith("/product_families/") ? Json(HttpStatusCode.OK, envelope) : NotFound();

        var plans = await service.GetSubscriptionPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("eshop-pro", plan.Handle);
    }

    [Fact]
    public async Task GetSubscriptionPlansAsync_UsesBaseUrlOverrideVerbatim()
    {
        var (service, handler) = CreateService(new MaxioOptions
        {
            ApiKey = "test-api-key",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = "https://billing.example.com/maxio-gateway"
        });
        handler.Responder = (method, path, _) =>
            path.StartsWith("/maxio-gateway/product_families/") ? Json(HttpStatusCode.OK, ProductListJson) : NotFound();

        var plans = await service.GetSubscriptionPlansAsync();

        Assert.Equal(2, plans.Count);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://billing.example.com/maxio-gateway/product_families/handle:eshop-subscribe/products.json?per_page=200&page=1",
            request.Uri?.ToString());
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerThenSubscription_WithDeterministicReference()
    {
        var (service, handler) = CreateService();
        handler.Responder = WithSite((method, path, body) =>
        {
            if (method == HttpMethod.Get && path.StartsWith("/customers/lookup.json")) return NotFound();
            if (method == HttpMethod.Post && path == "/customers.json") return Json(HttpStatusCode.OK, CustomerJson);
            if (method == HttpMethod.Get && path.StartsWith("/subscriptions/lookup.json")) return NotFound();
            if (method == HttpMethod.Post && path == "/subscriptions.json")
                return Json(HttpStatusCode.Created, SubscriptionJson(501, "active", "user-1:eshop-pro"));
            return NotFound();
        });

        var outcome = await service.SubscribeAsync("user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(501, outcome.Subscription.Id);
        Assert.Equal("active", outcome.Subscription.State);
        Assert.Equal("eshop-pro", outcome.Subscription.PlanHandle);
        Assert.Equal(new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero), outcome.Subscription.CurrentPeriodEndsAt);

        var customerPost = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/customers.json");
        using (var document = JsonDocument.Parse(customerPost.Body!))
        {
            var customer = document.RootElement.GetProperty("customer");
            Assert.Equal("user-1", customer.GetProperty("reference").GetString());
            Assert.Equal("demouser", customer.GetProperty("first_name").GetString());
            Assert.Equal("demouser@microsoft.com", customer.GetProperty("email").GetString());
        }

        var subscriptionPost = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json");
        using (var document = JsonDocument.Parse(subscriptionPost.Body!))
        {
            var subscription = document.RootElement.GetProperty("subscription");
            Assert.Equal("eshop-pro", subscription.GetProperty("product_handle").GetString());
            Assert.Equal(101, subscription.GetProperty("customer_id").GetInt32());
            Assert.Equal("user-1:eshop-pro", subscription.GetProperty("reference").GetString());
            // Relationship Invoicing site: subscriptions are created without a card
            // via invoice-style collection.
            Assert.Equal("remittance", subscription.GetProperty("payment_collection_method").GetString());
        }
    }

    [Fact]
    public async Task SubscribeAsync_UsesInvoiceCollection_OnLegacyStatementsSite()
    {
        var (service, handler) = CreateService();
        handler.Responder = WithSite((method, path, body) =>
        {
            if (method == HttpMethod.Get && path.StartsWith("/customers/lookup.json")) return NotFound();
            if (method == HttpMethod.Post && path == "/customers.json") return Json(HttpStatusCode.OK, CustomerJson);
            if (method == HttpMethod.Get && path.StartsWith("/subscriptions/lookup.json")) return NotFound();
            if (method == HttpMethod.Post && path == "/subscriptions.json")
                return Json(HttpStatusCode.Created, SubscriptionJson(501, "active", "user-1:eshop-pro"));
            return NotFound();
        }, relationshipInvoicing: false);

        await service.SubscribeAsync("user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro");

        var subscriptionPost = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json");
        using var document = JsonDocument.Parse(subscriptionPost.Body!);
        Assert.Equal("invoice",
            document.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscription_WithoutCreatingDuplicates()
    {
        var (service, handler) = CreateService();
        handler.Responder = WithSite((method, path, body) =>
        {
            if (method == HttpMethod.Get && path.StartsWith("/customers/lookup.json")) return Json(HttpStatusCode.OK, CustomerJson);
            if (method == HttpMethod.Get && path.StartsWith("/subscriptions/lookup.json"))
                return Json(HttpStatusCode.OK, SubscriptionJson(501, "active", "user-1:eshop-pro"));
            return NotFound();
        });

        var outcome = await service.SubscribeAsync("user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(501, outcome.Subscription.Id);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubscribeAsync_ResubscribesWithUniqueReference_AfterCanceledSubscription()
    {
        var (service, handler) = CreateService();
        handler.Responder = WithSite((method, path, body) =>
        {
            if (method == HttpMethod.Get && path.StartsWith("/customers/lookup.json")) return Json(HttpStatusCode.OK, CustomerJson);
            if (method == HttpMethod.Get && path.StartsWith("/subscriptions/lookup.json"))
                return Json(HttpStatusCode.OK, SubscriptionJson(501, "canceled", "user-1:eshop-pro"));
            if (method == HttpMethod.Post && path == "/subscriptions.json")
                return Json(HttpStatusCode.Created, SubscriptionJson(502, "active", "user-1:eshop-pro-20270122000000000"));
            return NotFound();
        });

        var outcome = await service.SubscribeAsync("user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(502, outcome.Subscription.Id);

        var subscriptionPost = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json");
        using var document = JsonDocument.Parse(subscriptionPost.Body!);
        var reference = document.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
        Assert.StartsWith("user-1:eshop-pro-", reference);
        Assert.NotEqual("user-1:eshop-pro", reference);
    }

    [Fact]
    public async Task SubscribeAsync_RecoversFromDuplicateReferenceRace()
    {
        var lookupCount = 0;
        var (service, handler) = CreateService();
        handler.Responder = WithSite((method, path, body) =>
        {
            if (method == HttpMethod.Get && path.StartsWith("/customers/lookup.json")) return Json(HttpStatusCode.OK, CustomerJson);
            if (method == HttpMethod.Get && path.StartsWith("/subscriptions/lookup.json"))
            {
                lookupCount++;
                // First lookup (pre-check): nothing yet. Second lookup (after the 422):
                // a concurrent request won the race and created the subscription.
                return lookupCount == 1
                    ? NotFound()
                    : Json(HttpStatusCode.OK, SubscriptionJson(501, "active", "user-1:eshop-pro"));
            }
            if (method == HttpMethod.Post && path == "/subscriptions.json")
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["reference has already been taken"]}""");
            return NotFound();
        });

        var outcome = await service.SubscribeAsync("user-1", "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(501, outcome.Subscription.Id);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmpty_WhenCustomerUnknown()
    {
        var (service, handler) = CreateService();
        handler.Responder = (method, path, body) => NotFound();

        var subscriptions = await service.GetSubscriptionsAsync("unknown-user");

        Assert.Empty(subscriptions);
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains("/subscriptions.json"));
    }

    [Fact]
    public async Task GetSubscriptionsAsync_MapsCustomerSubscriptions()
    {
        var (service, handler) = CreateService();
        handler.Responder = (method, path, body) =>
        {
            if (method == HttpMethod.Get && path.StartsWith("/customers/lookup.json")) return Json(HttpStatusCode.OK, CustomerJson);
            if (method == HttpMethod.Get && path.StartsWith("/customers/101/subscriptions.json"))
                return Json(HttpStatusCode.OK, SubscriptionListJson(101));
            return NotFound();
        };

        var subscriptions = await service.GetSubscriptionsAsync("user-1");

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(501, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero), subscription.CurrentPeriodEndsAt);
    }

    [Fact]
    public async Task OperationsThrowConfigurationException_WhenNotConfigured()
    {
        var (service, handler) = CreateService(new MaxioOptions { ApiKey = null, Subdomain = "test-site", ProductFamilyHandle = "family" });

        await Assert.ThrowsAsync<MaxioConfigurationException>(() => service.GetSubscriptionPlansAsync());
        await Assert.ThrowsAsync<MaxioConfigurationException>(() => service.GetSubscriptionsAsync("user-1"));
        await Assert.ThrowsAsync<MaxioConfigurationException>(
            () => service.SubscribeAsync("user-1", "user", "user@example.com", "eshop-pro"));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task OperationsThrowConfigurationException_WhenSubdomainMissing()
    {
        var (service, _) = CreateService(new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family" });

        await Assert.ThrowsAsync<MaxioConfigurationException>(() => service.GetSubscriptionPlansAsync());
    }

    /// <summary>
    /// Records requests and replays canned responses; no network access.
    /// </summary>
    private sealed class StubMaxioHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = new();

        public Func<HttpMethod, string, string?, HttpResponseMessage> Responder { get; set; } =
            (_, _, _) => new(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri?.PathAndQuery ?? string.Empty;
            lock (Requests)
            {
                Requests.Add(new RecordedRequest(request.Method, path, request.RequestUri, body));
            }

            return Responder(request.Method, path, body);
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, string Path, Uri? Uri, string? Body);
}