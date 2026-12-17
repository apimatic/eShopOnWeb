using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioSubscriptionBillingServiceTests
{
    [Fact]
    public async Task GetAvailablePlans_FiltersArchived_AndMarksDefaultPlan()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler, new MaxioOptions
        {
            ApiKey = "test-key",
            BaseUrl = "https://api.example.test",
            Subdomain = "ignored-subdomain",
            ProductFamilyHandle = "eshop-subscribe"
        });

        var plans = await service.GetAvailablePlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(p => p.Handle).ToArray());
        Assert.True(plans.Single(p => p.Handle == "eshop-pro").IsDefault);
        Assert.False(plans.Single(p => p.Handle == "basic-plan").IsDefault);
        Assert.All(handler.RequestUris, uri => Assert.StartsWith("https://api.example.test/", uri.ToString()));
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_ThenReusesThem()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);
        var customer = new BillingCustomerProfile("user-123", "shopper@example.com", "Shopper", "Example");

        var first = await service.SubscribeAsync(customer, "eshop-pro", null);
        var second = await service.SubscribeAsync(customer, "eshop-pro", null);

        Assert.False(first.AlreadyExisted);
        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal("active", first.Subscription.State);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal("eshop-pro", first.Subscription.PlanHandle);
        Assert.NotNull(first.Subscription.NextBillingDate);
        Assert.Equal(1, handler.CreateCustomerCalls);
        Assert.Equal(1, handler.CreateSubscriptionCalls);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", handler.SubscriptionRequestBodies.Single());
        Assert.Contains("\"payment_collection_method\":\"remittance\"", handler.SubscriptionRequestBodies.Single());
        Assert.Contains("eshop-user:user-123", handler.CustomerRequestBodies.Single());
    }

    [Fact]
    public async Task SubscribeAsync_DoubleClick_Concurrently_CreatesOneSubscription()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);
        var customer = new BillingCustomerProfile("user-race", "race@example.com", "Race", "Tester");

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.SubscribeAsync(customer, "eshop-pro", null)));

        Assert.Equal(1, results.Count(r => !r.AlreadyExisted));
        Assert.Equal(4, results.Count(r => r.AlreadyExisted));
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Equal(1, handler.CreateCustomerCalls);
        Assert.Equal(1, handler.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task SubscribeAsync_UnknownPlan_ThrowsNotFound()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);
        var customer = new BillingCustomerProfile("user-unknown", "unknown@example.com", "Unknown", "Plan");

        var exception = await Assert.ThrowsAsync<BillingException>(() =>
            service.SubscribeAsync(customer, "does-not-exist", null));

        Assert.Equal(BillingErrorType.NotFound, exception.ErrorType);
    }

    private static MaxioSubscriptionBillingService CreateService(FakeMaxioHandler handler, MaxioOptions? options = null)
    {
        options ??= new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        };

        var httpClient = new HttpClient(handler);
        var client = new MaxioApiClient(httpClient, Options.Create(options), NullLogger<MaxioApiClient>.Instance);
        return new MaxioSubscriptionBillingService(client, Options.Create(options), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        private readonly object _sync = new();
        private bool _customerExists;
        private bool _subscriptionExists;

        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }
        public List<string> CustomerRequestBodies { get; } = new();
        public List<string> SubscriptionRequestBodies { get; } = new();
        public List<Uri> RequestUris { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method;

            lock (_sync)
            {
                RequestUris.Add(request.RequestUri);

                if (method == HttpMethod.Get && path.Contains("product_families/handle:", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, ProductsJson);
                }

                if (method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
                {
                    return _customerExists
                        ? JsonResponse(HttpStatusCode.OK, CustomerEnvelopeJson)
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
                {
                    CreateCustomerCalls++;
                    CustomerRequestBodies.Add(body ?? string.Empty);
                    _customerExists = true;
                    return JsonResponse(HttpStatusCode.OK, CustomerEnvelopeJson);
                }

                if (method == HttpMethod.Get && path.EndsWith("/customers/1/subscriptions.json", StringComparison.Ordinal))
                {
                    var json = _subscriptionExists ? $"[{SubscriptionEnvelopeJson}]" : "[]";
                    return JsonResponse(HttpStatusCode.OK, json);
                }

                if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
                {
                    CreateSubscriptionCalls++;
                    SubscriptionRequestBodies.Add(body ?? string.Empty);
                    _subscriptionExists = true;
                    return JsonResponse(HttpStatusCode.Created, SubscriptionEnvelopeJson);
                }

                return JsonResponse(HttpStatusCode.NotFound, "{\"errors\":[\"unexpected request\"]}");
            }
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        {
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        private const string ProductsJson = """
            [
              { "product": { "id": 10, "name": "Pro Plan", "handle": "eshop-pro", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "archived_at": null } },
              { "product": { "id": 11, "name": "Basic Plan", "handle": "basic-plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "archived_at": null } },
              { "product": { "id": 12, "name": "Archived Plan", "handle": "archived-plan", "price_in_cents": 100, "interval": 1, "interval_unit": "month", "archived_at": "2025-01-01T00:00:00Z" } }
            ]
            """;

        private const string CustomerEnvelopeJson = """
            { "customer": { "id": 1, "first_name": "Shopper", "last_name": "Example", "email": "shopper@example.com", "reference": "eshop-user:user-123" } }
            """;

        private const string SubscriptionEnvelopeJson = """
            {
              "subscription": {
                "id": 501,
                "state": "active",
                "reference": "eshop-sub:user-123:eshop-pro",
                "product_price_in_cents": 29900,
                "next_assessment_at": "2027-01-17T20:09:31+05:00",
                "current_period_ends_at": "2027-01-17T20:09:31+05:00",
                "current_period_started_at": "2026-12-17T20:09:31+05:00",
                "created_at": "2026-12-17T20:09:31+05:00",
                "activated_at": "2026-12-17T20:09:33+05:00",
                "canceled_at": null,
                "customer": { "id": 1 },
                "product": { "id": 10, "name": "Pro Plan", "handle": "eshop-pro", "price_in_cents": 29900, "interval": 1, "interval_unit": "month" }
              }
            }
            """;
    }
}
