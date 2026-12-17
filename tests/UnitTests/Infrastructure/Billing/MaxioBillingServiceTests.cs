using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingServiceTests
{
    private static MaxioBillingService CreateService(FakeMaxioHandler handler)
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "ignored-when-base-url-is-set",
            ProductFamilyHandle = "family",
            BaseUrl = "https://maxio.test/"
        });

        return new MaxioBillingService(
            new HttpClient(handler),
            options,
            NullLogger<MaxioBillingService>.Instance);
    }

    [Fact]
    public async Task ListPlansAsync_MapsActiveProducts_AndFiltersArchived()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);

        var plans = await service.ListPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("pro", plan.Handle);
        Assert.Equal("Pro Plan", plan.Name);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal("month", plan.IntervalUnit);
        Assert.Equal("family", plan.ProductFamilyHandle);
        Assert.Equal("test-api-key", handler.LastApiKey);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_AndIsIdempotent()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);
        var subscriber = new SubscriberInfo("shopper@example.com", "shopper@example.com", "shopper", "Shopper");

        var first = await service.SubscribeAsync(subscriber, "pro");

        Assert.True(first.Created);
        Assert.Equal(1, handler.CustomerCreateCount);
        Assert.Equal(1, handler.SubscriptionCreateCount);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", handler.LastSubscriptionBody);
        Assert.Contains("\"product_handle\":\"pro\"", handler.LastSubscriptionBody);
        Assert.Contains("\"reference\":\"eshop:shopper@example.com:pro\"", handler.LastSubscriptionBody);
        Assert.Equal("active", first.Subscription.State);
        Assert.Equal("pro", first.Subscription.ProductHandle);

        var second = await service.SubscribeAsync(subscriber, "pro");

        Assert.False(second.Created);
        Assert.Equal(1, handler.CustomerCreateCount);
        Assert.Equal(1, handler.SubscriptionCreateCount);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);

        var subscriptions = await service.GetSubscriptionsAsync("eshop:missing@example.com");

        Assert.Empty(subscriptions);
    }

    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        public int CustomerCreateCount { get; private set; }
        public int SubscriptionCreateCount { get; private set; }
        public string? LastSubscriptionBody { get; private set; }
        public string? LastApiKey { get; private set; }

        private bool _customerExists;
        private bool _subscriptionExists;

        private const string CustomerJson = """
            {"customer":{"id":123,"reference":"eshop:shopper@example.com","email":"shopper@example.com","first_name":"shopper","last_name":"Shopper"}}
            """;

        private const string SubscriptionJson = """
            {"subscription":{"id":456,"reference":"eshop:shopper@example.com:pro","state":"active","product_price_in_cents":29900,"currency":"USD","current_period_started_at":"2026-12-18T00:00:00+00:00","current_period_ends_at":"2027-01-18T00:00:00+00:00","next_assessment_at":"2027-01-18T00:00:00+00:00","activated_at":"2026-12-18T00:00:00+00:00","created_at":"2026-12-18T00:00:00+00:00","canceled_at":null,"payment_collection_method":"remittance","product":{"handle":"pro","name":"Pro Plan","interval":1,"interval_unit":"month"},"customer":{"id":123,"reference":"eshop:shopper@example.com","email":"shopper@example.com"}}}
            """;

        private const string ProductsJson = """
            [{"product":{"id":1,"handle":"pro","name":"Pro Plan","description":"Pro plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null,"product_family":{"id":10,"handle":"family"}}},
             {"product":{"id":2,"handle":"old","name":"Old Plan","description":null,"price_in_cents":100,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":"2026-01-01T00:00:00+00:00","product_family":{"id":10,"handle":"family"}}}]
            """;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastApiKey = request.Headers.Authorization?.Parameter is { } parameter
                ? Encoding.ASCII.GetString(Convert.FromBase64String(parameter)).Split(':')[0]
                : null;

            var pathAndQuery = request.RequestUri!.PathAndQuery;

            if (request.Method == HttpMethod.Get && pathAndQuery.StartsWith("/product_families/handle:family/products.json"))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (request.Method == HttpMethod.Get && pathAndQuery.StartsWith("/customers/lookup.json?reference="))
            {
                return _customerExists
                    ? Json(HttpStatusCode.OK, CustomerJson)
                    : Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/customers.json")
            {
                CustomerCreateCount++;
                _customerExists = true;
                return Json(HttpStatusCode.Created, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && pathAndQuery == "/customers/123/subscriptions.json")
            {
                return Json(HttpStatusCode.OK, _subscriptionExists ? $"[{SubscriptionJson}]" : "[]");
            }

            if (request.Method == HttpMethod.Get && pathAndQuery.StartsWith("/subscriptions/lookup.json?reference="))
            {
                return _subscriptionExists
                    ? Json(HttpStatusCode.OK, SubscriptionJson)
                    : Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/subscriptions.json")
            {
                SubscriptionCreateCount++;
                LastSubscriptionBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                _subscriptionExists = true;
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            return Json(HttpStatusCode.NotFound, string.Empty);
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string body)
        {
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
