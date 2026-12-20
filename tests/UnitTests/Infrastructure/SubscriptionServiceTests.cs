using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class SubscriptionServiceTests
{
    private static readonly MaxioSettings Settings = new()
    {
        ApiKey = "test-key-not-a-real-secret",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        BaseUrl = "https://maxio.test.local/"
    };

    [Fact]
    public async Task GetPlans_MapsSpecProductAndPricePointFields()
    {
        var backend = new FakeMaxioHandler();
        var service = CreateService(backend);

        var plans = await service.GetPlansAsync();

        Assert.Equal(2, plans.Count);
        var pro = plans.Single(p => p.Handle == "eshop-pro");
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(299m, pro.Price);
        Assert.Equal("USD", pro.Currency);
        Assert.Equal("pro-default", pro.PricePointHandle);
        Assert.Equal("month", pro.IntervalUnit);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscriptionOnce_AndReturnsCurrentPeriodEndAsNextBillingDate()
    {
        var backend = new FakeMaxioHandler();
        var service = CreateService(backend);

        var first = await service.SubscribeAsync("Shopper@Example.com", "eshop-pro");
        var second = await service.SubscribeAsync("shopper@example.com", "ESHOP-PRO");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(500, first.Subscription.Id);
        Assert.Equal(second.Subscription.Id, first.Subscription.Id);
        Assert.Equal("active", first.Subscription.State);
        Assert.Equal("eshop-pro", first.Subscription.PlanHandle);
        Assert.Equal(299m, first.Subscription.Price);
        Assert.Equal("USD", first.Subscription.Currency);
        Assert.Equal("pro-default", first.Subscription.PricePointHandle);
        Assert.NotNull(first.Subscription.NextBillingDate);
        Assert.True(first.Subscription.NextBillingDate > DateTimeOffset.UtcNow.AddDays(20));
        Assert.Equal(1, backend.CustomersCreated);
        Assert.Equal(1, backend.SubscriptionsCreated);
        Assert.Contains("next_billing_at", backend.LastSubscriptionRequestBody);
        Assert.Equal("eshop:shopper@example.com", backend.LastCustomerReference);
    }

    [Fact]
    public async Task GetMySubscriptions_ReturnsOnlyTheAuthenticatedUsersActiveSubscriptions()
    {
        var backend = new FakeMaxioHandler();
        var service = CreateService(backend);
        await service.SubscribeAsync("shopper@example.com", "eshop-pro");

        var mine = await service.GetMySubscriptionsAsync("shopper@example.com");

        Assert.Single(mine);
        Assert.Equal(500, mine[0].Id);
        Assert.Equal("eshop-pro", mine[0].PlanHandle);
        Assert.Equal(299m, mine[0].Price);
    }

    [Fact]
    public async Task GetMySubscriptions_WithoutMaxioCustomer_ReturnsEmptyList()
    {
        var backend = new FakeMaxioHandler { CustomerExists = false };
        var service = CreateService(backend);

        var mine = await service.GetMySubscriptionsAsync("nobody@example.com");

        Assert.Empty(mine);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_ThrowsPlanNotFound()
    {
        var backend = new FakeMaxioHandler();
        var service = CreateService(backend);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync("shopper@example.com", "no-such-plan"));
        Assert.Equal(0, backend.CustomersCreated);
    }

    [Fact]
    public async Task Subscribe_MaxioValidationError_IsReportedWithProviderMessage()
    {
        var backend = new FakeMaxioHandler { SubscriptionCreateError = "No payment method was on file for the balance" };
        var service = CreateService(backend);

        var error = await Assert.ThrowsAsync<MaxioApiException>(
            () => service.SubscribeAsync("shopper@example.com", "eshop-pro"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        Assert.Contains("No payment method was on file", error.Message);
    }

    private static ISubscriptionService CreateService(FakeMaxioHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(Settings.BaseUrl!) };
        var maxio = new MaxioApiClient(httpClient, Options.Create(Settings), NullLogger<MaxioApiClient>.Instance);
        return new SubscriptionService(maxio, Options.Create(Settings), NullLogger<SubscriptionService>.Instance);
    }

    /// <summary>Stub of the exact Maxio endpoints used by the feature, with spec-shaped payloads.</summary>
    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        public int CustomersCreated { get; private set; }
        public int SubscriptionsCreated { get; private set; }
        public bool CustomerExists { get; set; }
        public string? SubscriptionCreateError { get; set; }
        public string LastSubscriptionRequestBody { get; private set; } = string.Empty;
        public string? LastCustomerReference { get; private set; }

        private bool _customerCreated;
        private JsonElement? _createdSubscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            var method = request.Method;
            var page = query.Split('&').FirstOrDefault(p => p.StartsWith("page=")) is { } p && int.TryParse(p[5..], out var parsedPage)
                ? parsedPage
                : 1;

            if (method == HttpMethod.Get && path.StartsWith("/product_families/handle:test-family/products", StringComparison.Ordinal))
            {
                if (page > 1) return Json("[]");
                return Json("""
                    [{"product":{"id":10,"name":"Pro Plan","handle":"eshop-pro","description":null,
                       "price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,
                       "default_product_price_point_id":100,"product_price_point_id":100}},
                     {"product":{"id":11,"name":"Basic Plan","handle":"basic-plan","description":null,
                       "price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false,
                       "default_product_price_point_id":101,"product_price_point_id":101}}]
                    """);
            }

            if (method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                if (page > 1) return Json("""{"price_points":[]}""");
                var productId = path.Split('/')[2];
                var pricePointId = productId == "10" ? 100 : 101;
                var cents = productId == "10" ? 29900 : 2900;
                return Json($$"""{"price_points":[{"id":{{pricePointId}},"handle":"{{(productId == "10" ? "pro-default" : "basic-default")}}","price_in_cents":{{cents}},"interval":1,"interval_unit":"month","type":"default","currency_prices":[{"currency":"USD","role":"baseline","price":{{cents}}}]}]}""");
            }

            if (method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return CustomerExists || _customerCreated
                    ? Json("""{"customer":{"id":101,"email":"shopper@example.com","reference":"eshop:shopper@example.com"}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (method == HttpMethod.Post && path == "/customers.json")
            {
                CustomersCreated++;
                _customerCreated = true;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                LastCustomerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                return Json("""{"customer":{"id":101,"email":"shopper@example.com","reference":"eshop:shopper@example.com"}}""");
            }

            if (method == HttpMethod.Get && path == "/subscriptions.json")
            {
                if (page > 1) return Json("[]");
                return Json(_createdSubscription is null
                    ? "[]"
                    : $"[{{\"subscription\":{_createdSubscription.Value.GetRawText()}}}]");
            }

            if (method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                return _createdSubscription is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json($"{{\"subscription\":{_createdSubscription.Value.GetRawText()}}}");
            }

            if (method == HttpMethod.Post && path == "/subscriptions.json")
            {
                LastSubscriptionRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (SubscriptionCreateError is not null)
                {
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent($$"""{"errors":["{{SubscriptionCreateError}}"]}""", Encoding.UTF8, "application/json")
                    };
                }

                SubscriptionsCreated++;
                using var body = JsonDocument.Parse(LastSubscriptionRequestBody);
                var subscription = body.RootElement.GetProperty("subscription");
                var nextBilling = subscription.GetProperty("next_billing_at").GetString();
                var created = JsonDocument.Parse($$"""
                    {"id":500,"state":"active","currency":"USD","product_price_in_cents":29900,
                     "product_price_point_id":100,"current_period_ends_at":"{{nextBilling}}",
                     "created_at":"2026-12-21T00:00:00Z",
                     "customer":{"id":101},
                     "product":{"id":10,"name":"Pro Plan","handle":"eshop-pro","interval":1,"interval_unit":"month"},
                     "reference":"eshop:shopper@example.com:eshop-pro"}
                    """);
                _createdSubscription = created.RootElement.Clone();
                return Json("""{"subscription":PLACEHOLDER}""".Replace("PLACEHOLDER", created.RootElement.GetRawText()));
            }

            throw new InvalidOperationException($"Unexpected Maxio request: {method} {request.RequestUri}");
        }

        private static HttpResponseMessage Json(string content) =>
            new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    }
}
