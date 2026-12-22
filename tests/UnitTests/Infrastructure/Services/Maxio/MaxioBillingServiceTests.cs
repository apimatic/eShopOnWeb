using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Services.Maxio;

/// <summary>
/// Unit tests for <see cref="MaxioBillingService"/> covering the idempotency guarantees of
/// the Maxio subscription integration. The Maxio API is stubbed at the HttpMessageHandler
/// level, so no network access is required.
/// </summary>
public class MaxioBillingServiceTests
{
    private const string FamiliesJson = """
        [
          {"product_family":{"id":1,"name":"eShopSubscribe","handle":"eshop-subscribe","archived_at":null}},
          {"product_family":{"id":2,"name":"Other Family","handle":"other-family","archived_at":null}}
        ]
        """;

    private const string ProductsJson = """
        [
          {"product":{"id":10,"name":"Pro Plan","handle":"eshop-pro","description":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null,"product_family":{"id":1,"name":"eShopSubscribe","handle":"eshop-subscribe"}}},
          {"product":{"id":11,"name":"Old Plan","handle":"old-plan","description":null,"price_in_cents":100,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":"2026-01-01T00:00:00+00:00","product_family":{"id":1,"name":"eShopSubscribe","handle":"eshop-subscribe"}}}
        ]
        """;

    private const string SiteJson = """
        {"site":{"id":93062,"name":"Test Site","subdomain":"test-site","currency":"USD"}}
        """;

    private const string CustomerJson = """
        {"customer":{"id":100433704,"reference":"user-guid-1","email":"demouser@microsoft.com","first_name":"demouser","last_name":"demouser"}}
        """;

    private const string ActiveSubscriptionJson = """
        [{"subscription":{"id":555,"state":"active","currency":"USD","product_price_in_cents":29900,"next_assessment_at":"2027-01-22T22:44:17+05:00","current_period_started_at":"2026-12-22T22:44:17+05:00","current_period_ends_at":"2027-01-22T22:44:17+05:00","created_at":"2026-12-22T22:44:17+05:00","cancel_at_end_of_period":false,"product":{"id":10,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}]
        """;

    private const string CanceledSubscriptionJson = """
        [{"subscription":{"id":554,"state":"canceled","currency":"USD","product_price_in_cents":29900,"next_assessment_at":null,"created_at":"2026-11-01T00:00:00+05:00","cancel_at_end_of_period":false,"product":{"id":10,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}]
        """;

    private const string CreatedSubscriptionJson = """
        {"subscription":{"id":556,"state":"active","currency":"USD","product_price_in_cents":29900,"next_assessment_at":"2027-01-22T22:44:17+05:00","current_period_started_at":"2026-12-22T22:44:17+05:00","current_period_ends_at":"2027-01-22T22:44:17+05:00","created_at":"2026-12-22T22:44:17+05:00","cancel_at_end_of_period":false,"product":{"id":10,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
        """;

    private static readonly MaxioSubscribeRequest SubscribeRequest = new(
        CustomerReference: "user-guid-1",
        Email: "demouser@microsoft.com",
        FirstName: "demouser",
        LastName: "demouser",
        PlanHandle: "eshop-pro");

    [Fact]
    public async Task ListPlansAsync_FiltersToConfiguredFamily_SkipsArchivedProducts_IncludesSiteCurrency()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            throw new InvalidOperationException($"Unexpected request: {url}");
        });

        var plans = await CreateService(handler).ListPlansAsync();

        Assert.Single(plans); // the archived "old-plan" is filtered out
        var plan = plans[0];
        Assert.Equal(10, plan.Id);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal("Pro Plan", plan.Name);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal("USD", plan.Currency);
        Assert.Equal(1, plan.Interval);
        Assert.Equal("month", plan.IntervalUnit);
        Assert.False(plan.RequireCreditCard);

        Assert.Contains(handler.Requests, r => r.Url.Contains("/products.json?product_family_id=1&", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListPlansAsync_Throws_WhenConfiguredProductFamilyIsMissing()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json("""[{"product_family":{"id":2,"name":"Other Family","handle":"other-family","archived_at":null}}]""");
            }
            throw new InvalidOperationException($"Unexpected request: {url}");
        });

        var service = CreateService(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListPlansAsync());
    }

    [Fact]
    public async Task ListPlansAsync_UsesBaseUrlOverride_Verbatim()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/billing-api/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/billing-api/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/billing-api/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            throw new InvalidOperationException($"Unexpected request: {url}");
        });

        var settings = new MaxioSettings
        {
            ApiKey = "test-api-key",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = "https://maxio.internal.example.test/billing-api"
        };

        var plans = await CreateService(handler, settings).ListPlansAsync();

        Assert.Single(plans);
        Assert.All(handler.Requests, r => Assert.StartsWith("https://maxio.internal.example.test/billing-api/", r.Url, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_UsingRemittanceCollection()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            if (request.Method == HttpMethod.Get && url.StartsWith("/customers.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound); // customer does not exist yet
            }
            if (request.Method == HttpMethod.Post && url.StartsWith("/customers.json", StringComparison.Ordinal)) return Json(CustomerJson);
            if (request.Method == HttpMethod.Get && url.Contains("/subscriptions.json", StringComparison.Ordinal)) return Json("[]");
            if (request.Method == HttpMethod.Post && url.StartsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(CreatedSubscriptionJson, HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var result = await CreateService(handler).SubscribeAsync(SubscribeRequest);

        Assert.True(result.Created);
        Assert.Equal(556, result.Subscription.Id);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", result.Subscription.PlanName);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 22, 22, 44, 17, TimeSpan.FromHours(5)), result.Subscription.NextBillingDate);

        var createCustomer = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Url.Contains("/customers.json", StringComparison.Ordinal));
        Assert.Contains("\"reference\":\"user-guid-1\"", createCustomer.Body);
        Assert.Contains("\"email\":\"demouser@microsoft.com\"", createCustomer.Body);
        Assert.Contains("\"first_name\":\"demouser\"", createCustomer.Body);
        Assert.Contains("\"last_name\":\"demouser\"", createCustomer.Body);

        var createSubscription = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Url.Contains("/subscriptions.json", StringComparison.Ordinal));
        Assert.Contains("\"customer_id\":100433704", createSubscription.Body);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", createSubscription.Body);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", createSubscription.Body);
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingActiveSubscription_WithoutCreating()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            if (request.Method == HttpMethod.Get && url.StartsWith("/customers.json", StringComparison.Ordinal)) return Json(CustomerJson);
            if (url.Contains("/subscriptions.json", StringComparison.Ordinal)) return Json(ActiveSubscriptionJson);
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var result = await CreateService(handler).SubscribeAsync(SubscribeRequest);

        Assert.False(result.Created);
        Assert.Equal(555, result.Subscription.Id);
        Assert.Equal("active", result.Subscription.State);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesNewSubscription_WhenPreviousOneIsCanceled()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            if (request.Method == HttpMethod.Get && url.StartsWith("/customers.json", StringComparison.Ordinal)) return Json(CustomerJson);
            if (request.Method == HttpMethod.Get && url.Contains("/subscriptions.json", StringComparison.Ordinal)) return Json(CanceledSubscriptionJson);
            if (request.Method == HttpMethod.Post && url.StartsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(CreatedSubscriptionJson, HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var result = await CreateService(handler).SubscribeAsync(SubscribeRequest);

        Assert.True(result.Created);
        Assert.Equal(556, result.Subscription.Id);
    }

    [Fact]
    public async Task SubscribeAsync_Throws_WhenPlanHandleIsUnknown_AndDoesNotCreateCustomer()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var service = CreateService(handler);

        await Assert.ThrowsAsync<MaxioPlanNotFoundException>(() =>
            service.SubscribeAsync(SubscribeRequest with { PlanHandle = "no-such-plan" }));

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubscribeAsync_RereadsCustomer_WhenCreateLosesReferenceUniquenessRace()
    {
        var customerReads = 0;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/product_families.json", StringComparison.Ordinal)) return Json(FamiliesJson);
            if (url.StartsWith("/products.json", StringComparison.Ordinal)) return Json(ProductsJson);
            if (url.StartsWith("/site.json", StringComparison.Ordinal)) return Json(SiteJson);
            if (request.Method == HttpMethod.Get && url.StartsWith("/customers.json", StringComparison.Ordinal))
            {
                // First read: not found. Second read (after the lost race): found.
                return ++customerReads == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(CustomerJson);
            }
            if (request.Method == HttpMethod.Post && url.StartsWith("/customers.json", StringComparison.Ordinal))
            {
                return Json(
                    """{"errors":["Reference: must be unique - that value has been taken."]}""",
                    HttpStatusCode.UnprocessableEntity);
            }
            if (request.Method == HttpMethod.Get && url.Contains("/subscriptions.json", StringComparison.Ordinal)) return Json("[]");
            if (request.Method == HttpMethod.Post && url.StartsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(CreatedSubscriptionJson, HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var result = await CreateService(handler).SubscribeAsync(SubscribeRequest);

        Assert.True(result.Created);
        Assert.Equal(556, result.Subscription.Id);
        var createSubscription = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Url.Contains("/subscriptions.json", StringComparison.Ordinal));
        Assert.Contains("\"customer_id\":100433704", createSubscription.Body);
    }

    [Fact]
    public async Task ListSubscriptionsAsync_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Get && url.StartsWith("/customers.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var service = CreateService(handler);

        var subscriptions = await service.ListSubscriptionsAsync("user-guid-1");

        Assert.Empty(subscriptions);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListSubscriptionsAsync_MapsAllStates()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Get && url.StartsWith("/customers.json", StringComparison.Ordinal)) return Json(CustomerJson);
            if (url.Contains("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json("""
                    [
                      {"subscription":{"id":555,"state":"active","currency":"USD","product_price_in_cents":29900,"product":{"id":10,"name":"Pro Plan","handle":"eshop-pro"}}},
                      {"subscription":{"id":554,"state":"canceled","currency":"USD","product_price_in_cents":29900,"product":{"id":11,"name":"Basic","handle":"basic-plan"}}}
                    ]
                    """);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var service = CreateService(handler);

        var subscriptions = await service.ListSubscriptionsAsync("user-guid-1");

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("eshop-pro", subscriptions[0].PlanHandle);
        Assert.Equal("canceled", subscriptions[1].State);
        Assert.Equal("basic-plan", subscriptions[1].PlanHandle);
    }

    private static IMaxioBillingService CreateService(StubHttpMessageHandler handler, MaxioSettings? settings = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton(Options.Create(settings ?? new MaxioSettings
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        }));
        services.AddHttpClient(MaxioHttpClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddSingleton<MaxioHttpClient>();
        services.AddSingleton<IMaxioBillingService, MaxioBillingService>();
        return services.BuildServiceProvider().GetRequiredService<IMaxioBillingService>();
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.ToString(), body));
            return _responder(request, body);
        }

        public sealed record RecordedRequest(HttpMethod Method, string Url, string? Body);
    }
}