using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.FunctionalTests.SubscriptionBilling;

/// <summary>
/// Service tests with a fake Maxio transport: no credentials or network required.
/// They lock in the verified request paths and JSON shapes from Maxio's OpenAPI export.
/// </summary>
public class SubscriptionServiceTests
{
    private const string CustomerJson =
        "{\"customer\":{\"id\":42,\"email\":\"demouser@microsoft.com\",\"reference\":\"eshopweb:demouser@microsoft.com\",\"first_name\":\"demouser\",\"last_name\":\"Subscriber\"}}";

    private const string SubscriptionJson =
        "{\"subscription\":{\"id\":99,\"state\":\"active\",\"reference\":\"eshopweb:demouser@microsoft.com:eshop-pro\"," +
        "\"product_price_in_cents\":29900,\"next_assessment_at\":\"2027-01-21T00:41:47+05:00\"," +
        "\"created_at\":\"2026-12-21T00:41:47+05:00\",\"customer\":{\"id\":42,\"email\":\"demouser@microsoft.com\"}," +
        "\"product\":{\"id\":7,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}}";

    [Fact]
    public async Task ListPlans_MapsOnlyActiveProductsByHandle()
    {
        var handler = new FakeMaxioHandler((_, _) => Json(HttpStatusCode.OK,
            "[" +
            "{\"product\":{\"id\":1,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false,\"archived_at\":null}}," +
            "{\"product\":{\"id\":2,\"handle\":\"old-plan\",\"name\":\"Old Plan\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\",\"archived_at\":\"2024-01-01T00:00:00Z\"}}," +
            "{\"product\":{\"id\":3,\"handle\":null,\"name\":\"No handle\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}" +
            "]"));
        var service = CreateService(handler);

        var plans = await service.ListPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal(299m, plan.Price);
        Assert.Equal("month", plan.IntervalUnit);
        Assert.False(plan.RequiresPaymentMethod);
        Assert.Contains("product_families/handle:eshop-plans/products.json", handler.Requests[0]);
    }

    [Fact]
    public async Task Subscribe_CreatesOnce_ThenReturnsTheSameSubscription()
    {
        var timesListed = 0;
        var createdSubscriptions = 0;
        var handler = new FakeMaxioHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json")) return Json(HttpStatusCode.NotFound, "{}");
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json")) return Json(HttpStatusCode.OK, CustomerJson);
            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json"))
            {
                timesListed++;
                return Json(HttpStatusCode.OK, timesListed == 1
                    ? "[]"
                    : "[" + SubscriptionJson + "]");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                createdSubscriptions++;
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var service = CreateService(handler);

        var first = await service.SubscribeAsync("demouser@microsoft.com", "eshop-pro");
        var second = await service.SubscribeAsync("demouser@microsoft.com", "eshop-pro");

        Assert.Equal(1, createdSubscriptions);
        Assert.Equal(99, first.Id);
        Assert.Equal(299m, first.Price);
        Assert.Equal("active", first.State);
        Assert.Equal("eshop-pro", first.PlanHandle);
        Assert.NotNull(first.NextBillingDate);
        Assert.False(first.AlreadySubscribed);
        Assert.True(second.AlreadySubscribed);
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task ListMySubscriptions_ReturnsEmptyForUnknownUser()
    {
        var handler = new FakeMaxioHandler((_, _) => Json(HttpStatusCode.NotFound, "{}"));
        var service = CreateService(handler);

        var subscriptions = await service.ListMySubscriptionsAsync("nobody@microsoft.com");

        Assert.Empty(subscriptions);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListMySubscriptions_MapsStateAndNextBillingDate()
    {
        var handler = new FakeMaxioHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json")
                ? Json(HttpStatusCode.OK, CustomerJson)
                : Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]"));
        var service = CreateService(handler);

        var subscriptions = await service.ListMySubscriptionsAsync("demouser@microsoft.com");

        var subscription = Assert.Single(subscriptions);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal(299m, subscription.Price);
        Assert.Equal("2027-01-21T00:41:47+05:00", subscription.NextBillingDate!.Value.ToString("yyyy-MM-ddTHH:mm:sszzz"));
    }

    private static SubscriptionService CreateService(FakeMaxioHandler handler)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-plans"
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MAXIO_ENVIRONMENT"] = "US" })
            .Build();
        var client = new MaxioApiClient(
            new HttpClient(handler),
            Options.Create(settings),
            configuration,
            NullLogger<MaxioApiClient>.Instance);

        return new SubscriptionService(client, new SubscriptionCoordinator(), NullLogger<SubscriptionService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
    };

    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public FakeMaxioHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) => _responder = responder;

        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return _responder(request, body);
        }
    }
}
