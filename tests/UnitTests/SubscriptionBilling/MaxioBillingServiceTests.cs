using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.SubscriptionBilling;

public class MaxioBillingServiceTests
{
    private const string FamilyJson =
        """[{"product_family":{"id":1,"handle":"eshop-subscribe"}}]""";

    private const string ProductsJson =
        """
        [
          {"product":{"id":7,"handle":"eshop-pro","name":"Pro Plan","description":null,
            "price_in_cents":29900,"interval":1,"interval_unit":"month",
            "product_price_point_name":"Default","product_family":{"id":1,"handle":"eshop-subscribe"}}},
          {"product":{"id":8,"handle":"other-plan","name":"Other","price_in_cents":100,
            "interval":1,"interval_unit":"month","product_family":{"id":2,"handle":"other-family"}}}
        ]
        """;

    private const string SubscriptionJson =
        """
        {"subscription":{"id":99,"state":"active","reference":"eshopweb:user:user-1:eshop-pro",
          "product_price_in_cents":29900,"next_assessment_at":"2027-01-01T00:00:00+00:00",
          "customer":{"id":42,"reference":"eshopweb:user:user-1"},
          "product":{"id":7,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,
            "interval":1,"interval_unit":"month"}}}
        """;

    private const string CustomerJson =
        """{"customer":{"id":42,"reference":"eshopweb:user:user-1","email":"shopper@example.com"}}""";

    [Fact]
    public async Task GetPlansAsync_uses_spec_paths_and_only_returns_family_plans()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/product_families.json" => JsonResponse(FamilyJson),
                "/products.json" => JsonResponse(ProductsJson),
                _ => JsonResponse("[]")
            });
        });
        var service = CreateService(handler);

        var plans = await service.GetPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Contains("products.json?page=1&per_page=200", handler.Requests[1].Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("unit-test-key:x")),
            handler.Requests[0].Authorization);
    }

    [Fact]
    public async Task SubscribeAsync_creates_customer_and_subscription_once_and_reuses_on_repeat()
    {
        var customerCreated = false;
        var subscriptionCreated = false;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("product_families.json")) return Task.FromResult(JsonResponse(FamilyJson));
            if (path.EndsWith("products.json")) return Task.FromResult(JsonResponse(ProductsJson));
            if (path.EndsWith("customers/lookup.json"))
            {
                return Task.FromResult(customerCreated
                    ? JsonResponse(CustomerJson)
                    : ErrorResponse(HttpStatusCode.NotFound));
            }
            if (path.EndsWith("customers.json") && request.Method == HttpMethod.Post)
            {
                customerCreated = true;
                return Task.FromResult(JsonResponse(CustomerJson, HttpStatusCode.OK));
            }
            if (path.EndsWith("subscriptions/lookup.json"))
            {
                return Task.FromResult(subscriptionCreated
                    ? JsonResponse(SubscriptionJson)
                    : ErrorResponse(HttpStatusCode.NotFound));
            }
            if (path.EndsWith("subscriptions.json") && request.Method == HttpMethod.Post)
            {
                subscriptionCreated = true;
                return Task.FromResult(JsonResponse(SubscriptionJson, HttpStatusCode.Created));
            }

            return Task.FromResult(ErrorResponse(HttpStatusCode.NotFound));
        });
        var service = CreateService(handler);
        var subscriber = new SubscriptionSubscriber("user-1", "shopper@example.com", "shopper", "Subscriber");

        var first = await service.SubscribeAsync(subscriber, "eshop-pro");
        var second = await service.SubscribeAsync(subscriber, "eshop-pro");

        Assert.Equal(99, first.Id);
        Assert.Equal(99, second.Id);
        Assert.Equal("active", second.State);
        Assert.Equal("eshop-pro", second.PlanHandle);
        Assert.Equal(29900, second.PriceInCents);
        Assert.Equal(42, second.CustomerId);
        Assert.Equal(DateTimeOffset.Parse("2027-01-01T00:00:00+00:00"), second.NextBillingDate);

        Assert.Single(handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.EndsWith("/customers.json")));
        Assert.Single(handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.EndsWith("/subscriptions.json")));

        var customerBody = Assert.Single(handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.EndsWith("/customers.json"))).Body!;
        using var customerRequest = JsonDocument.Parse(customerBody);
        Assert.Equal("eshopweb:user:user-1", customerRequest.RootElement.GetProperty("customer").GetProperty("reference").GetString());

        var subscriptionBody = Assert.Single(handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.EndsWith("/subscriptions.json"))).Body!;
        using var subscriptionRequest = JsonDocument.Parse(subscriptionBody);
        var subscription = subscriptionRequest.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", subscription.GetProperty("product_handle").GetString());
        Assert.Equal(42, subscription.GetProperty("customer_id").GetInt32());
        Assert.Equal("remittance", subscription.GetProperty("payment_collection_method").GetString());
        Assert.Equal("eshopweb:user:user-1:eshop-pro", subscription.GetProperty("reference").GetString());
    }

    [Fact]
    public async Task SubscribeAsync_recovers_when_customer_reference_is_created_concurrently()
    {
        var customerCreated = false;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("product_families.json")) return Task.FromResult(JsonResponse(FamilyJson));
            if (path.EndsWith("products.json")) return Task.FromResult(JsonResponse(ProductsJson));
            if (path.EndsWith("customers/lookup.json"))
            {
                return Task.FromResult(customerCreated
                    ? JsonResponse(CustomerJson)
                    : ErrorResponse(HttpStatusCode.NotFound));
            }
            if (path.EndsWith("customers.json") && request.Method == HttpMethod.Post)
            {
                customerCreated = true;
                return Task.FromResult(JsonResponse(
                    """{"errors":{"reference":"has already been taken"}}""", HttpStatusCode.UnprocessableEntity));
            }
            if (path.EndsWith("subscriptions/lookup.json")) return Task.FromResult(ErrorResponse(HttpStatusCode.NotFound));
            if (path.EndsWith("subscriptions.json") && request.Method == HttpMethod.Post)
                return Task.FromResult(JsonResponse(SubscriptionJson, HttpStatusCode.Created));

            return Task.FromResult(ErrorResponse(HttpStatusCode.NotFound));
        });
        var service = CreateService(handler);
        var subscriber = new SubscriptionSubscriber("user-1", "shopper@example.com", "shopper", "Subscriber");

        var subscription = await service.SubscribeAsync(subscriber, "eshop-pro");

        Assert.Equal(99, subscription.Id);
        Assert.Equal(42, subscription.CustomerId);
        Assert.Equal(2, handler.Requests.Count(r => r.Uri.Contains("/customers/lookup.json")));
    }

    [Fact]
    public async Task GetSubscriptionsForSubscriberAsync_returns_empty_when_customer_does_not_exist()
    {
        var handler = new StubHandler((request, _) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("customers/lookup.json")
                ? ErrorResponse(HttpStatusCode.NotFound)
                : JsonResponse("[]")));
        var service = CreateService(handler);

        var subscriptions = await service.GetSubscriptionsForSubscriberAsync("user-with-no-customer");

        Assert.Empty(subscriptions);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.Contains("/subscriptions.json"));
    }

    [Fact]
    public async Task BaseUrl_override_is_used_verbatim_as_api_base_address()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(ErrorResponse(HttpStatusCode.NotFound)));
        var service = CreateService(handler, "https://override.example.test/api-root");

        await service.GetSubscriptionsForSubscriberAsync("user-1");

        Assert.StartsWith("https://override.example.test/api-root/customers/lookup.json", handler.Requests[0].Uri);
    }

    [Fact]
    public async Task Provider_validation_errors_are_parsed_and_surfaced()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(
            JsonResponse("""{"errors":["Handle has already been taken"]}""", HttpStatusCode.UnprocessableEntity)));
        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => service.GetPlansAsync());

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Handle has already been taken", exception.Errors);
    }

    private static MaxioBillingService CreateService(StubHandler handler, string? baseUrl = null)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "unit-test-key",
            Subdomain = "unit-test-site",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = baseUrl ?? string.Empty
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MAXIO_ENVIRONMENT"] = "US" })
            .Build();
        return new MaxioBillingService(
            new HttpClient(handler),
            Options.Create(settings),
            configuration,
            NullLogger<MaxioBillingService>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ErrorResponse(HttpStatusCode status) =>
        new(status) { Content = new StringContent(string.Empty) };

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string? Body, string? Authorization);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
            _responder = responder;

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.ToString(), body,
                request.Headers.Authorization?.ToString()));
            return await _responder(request, cancellationToken);
        }
    }
}
