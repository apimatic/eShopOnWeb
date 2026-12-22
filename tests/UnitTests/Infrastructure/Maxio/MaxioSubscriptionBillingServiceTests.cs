using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Unit tests for the Maxio-backed subscription billing service. The Maxio HTTP API is
/// stubbed with an in-memory <see cref="HttpMessageHandler"/>, so the tests exercise the
/// real client (URLs, payloads, error handling) without network access.
/// </summary>
public class MaxioSubscriptionBillingServiceTests
{
    private const string FamilyHandle = "test-family";

    private static readonly ShopperIdentity Shopper = new(
        UserId: "8f2c9d3e-0000-0000-0000-000000000001",
        UserName: "demouser@microsoft.com",
        Email: "demouser@microsoft.com",
        FirstName: "Demouser",
        LastName: "Shopper");

    private static (MaxioSubscriptionBillingService Service, RecordedRequestLog Log) CreateService(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        string productFamilyHandle = FamilyHandle)
    {
        var log = new RecordedRequestLog();
        var handler = new StubHandler(log, responder);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://test.chargify.com/") };
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test",
            ProductFamilyHandle = productFamilyHandle,
        });

        var client = new MaxioClient(httpClient, options, NullLogger<MaxioClient>.Instance);
        var service = new MaxioSubscriptionBillingService(
            client, options, NullLogger<MaxioSubscriptionBillingService>.Instance);

        return (service, log);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("", Encoding.UTF8, "application/json") };

    [Fact]
    public async Task GetPlansAsync_ReturnsUnarchivedPlansOfConfiguredFamily()
    {
        var (service, log) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json")
            {
                return Json("""
                    [{"product_family":{"id":11,"handle":"other-family","name":"Other"}},
                     {"product_family":{"id":22,"handle":"test-family","name":"Test Family"}}]
                    """);
            }

            if (path == "/product_families/22/products.json")
            {
                return Json("""
                    [{"product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,
                                "interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}},
                     {"product":{"id":101,"handle":"old-plan","name":"Old Plan","price_in_cents":100,
                                "interval":1,"interval_unit":"month","archived_at":"2024-01-01T00:00:00Z"}}]
                    """);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        });

        var plans = await service.GetPlansAsync();

        Assert.Single(plans); // archived plan filtered out
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal("Pro Plan", plans[0].Name);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal(1, plans[0].Interval);
        Assert.Equal("month", plans[0].IntervalUnit);
        Assert.False(plans[0].RequireCreditCard);

        // The family was resolved by handle, not by a hard-coded id.
        Assert.Contains(log.Requests, r => r.Path == "/product_families/22/products.json");
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_WhenNoneExist()
    {
        var (service, log) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json")
            {
                return Json("""[{"product_family":{"id":22,"handle":"test-family"}}]""");
            }

            if (path == "/product_families/22/products.json")
            {
                return Json("""[{"product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return Json("""{"customer":{"id":501,"reference":"eshoponweb:customer:demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                return NotFound();
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return Json("""
                    {"subscription":{"id":9001,"state":"active","reference":"eshoponweb:sub:demouser@microsoft.com:eshop-pro",
                                     "product_price_in_cents":29900,"next_assessment_at":"2027-01-23T00:00:00Z",
                                     "product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"},
                                     "customer":{"id":501}}}
                    """, HttpStatusCode.Created);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        });

        var (subscription, wasCreated) = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(wasCreated);
        Assert.Equal(9001, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.ProductHandle);
        Assert.Equal(29900, subscription.ProductPriceInCents);
        Assert.Equal(501, subscription.CustomerId);
        Assert.NotNull(subscription.NextAssessmentAt);

        // Customer created exactly once, with the deterministic reference and required fields.
        var createCustomer = Assert.Single(log.Requests, r => r.Method == "POST" && r.Path == "/customers.json");
        using (var document = JsonDocument.Parse(createCustomer.Body!))
        {
            var customer = document.RootElement.GetProperty("customer");
            Assert.Equal("eshoponweb:customer:demouser@microsoft.com", customer.GetProperty("reference").GetString());
            Assert.Equal("demouser@microsoft.com", customer.GetProperty("email").GetString());
            Assert.Equal("Demouser", customer.GetProperty("first_name").GetString());
            Assert.Equal("Shopper", customer.GetProperty("last_name").GetString());
        }

        // Subscription created once, bound to the existing customer id, by plan handle,
        // with the idempotency reference and remittance collection (no card capture).
        var createSubscription = Assert.Single(log.Requests, r => r.Method == "POST" && r.Path == "/subscriptions.json");
        using (var document = JsonDocument.Parse(createSubscription.Body!))
        {
            var payload = document.RootElement.GetProperty("subscription");
            Assert.Equal(501, payload.GetProperty("customer_id").GetInt64());
            Assert.Equal("eshop-pro", payload.GetProperty("product_handle").GetString());
            Assert.Equal("eshoponweb:sub:demouser@microsoft.com:eshop-pro", payload.GetProperty("reference").GetString());
            Assert.Equal("remittance", payload.GetProperty("payment_collection_method").GetString());
        }
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscription_WithoutCreatingAnything()
    {
        var (service, log) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json")
            {
                return Json("""[{"product_family":{"id":22,"handle":"test-family"}}]""");
            }

            if (path == "/product_families/22/products.json")
            {
                return Json("""[{"product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json("""{"customer":{"id":501,"reference":"eshoponweb:customer:demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                return Json("""
                    {"subscription":{"id":9001,"state":"active","product_price_in_cents":29900,
                                     "product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900},
                                     "customer":{"id":501}}}
                    """);
            }

            throw new InvalidOperationException($"Unexpected write attempt: {request.Method} {path}");
        });

        var (subscription, wasCreated) = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.False(wasCreated);
        Assert.Equal(9001, subscription.Id);
        Assert.DoesNotContain(log.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsKeyNotFound_ForPlanOutsideConfiguredFamily()
    {
        var (service, _) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json")
            {
                return Json("""[{"product_family":{"id":22,"handle":"test-family"}}]""");
            }

            if (path == "/product_families/22/products.json")
            {
                return Json("""[{"product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.SubscribeAsync(Shopper, "not-in-family"));
    }

    [Fact]
    public async Task SubscribeAsync_Throws_WhenProductFamilyIsNotConfiguredOnSite()
    {
        var (service, _) = CreateService(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/product_families.json")
            {
                return Json("""[{"product_family":{"id":22,"handle":"some-other-family"}}]""");
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        }, productFamilyHandle: FamilyHandle);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPlansAsync());
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmpty_WhenShopperHasNoCustomer()
    {
        var (service, log) = CreateService(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/customers/lookup.json")
            {
                return NotFound();
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var subscriptions = await service.GetSubscriptionsAsync(Shopper);

        Assert.Empty(subscriptions);
        Assert.Single(log.Requests); // only the customer lookup happened
    }

    [Fact]
    public async Task GetSubscriptionsAsync_MapsCustomerSubscriptions()
    {
        var (service, _) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return Json("""{"customer":{"id":501,"reference":"eshoponweb:customer:demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/501/subscriptions.json")
            {
                return Json("""
                    [{"subscription":{"id":9001,"state":"active","reference":"eshoponweb:sub:demouser@microsoft.com:eshop-pro",
                                      "next_assessment_at":"2027-01-23T00:00:00Z","product_price_in_cents":29900,
                                      "product":{"id":100,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"},
                                      "customer":{"id":501}}}]
                    """);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        });

        var subscriptions = await service.GetSubscriptionsAsync(Shopper);

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(9001, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.ProductHandle);
        Assert.Equal(501, subscription.CustomerId);
        Assert.NotNull(subscription.NextAssessmentAt);
    }

    [Fact]
    public async Task MaxioClient_ThrowsMaxioApiException_WithErrorFromPayload()
    {
        var (service, _) = CreateService(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/customers/lookup.json")
            {
                return Json("""{"errors":["Resource not found"]}""", HttpStatusCode.UnprocessableEntity);
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => service.GetSubscriptionsAsync(Shopper));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.Contains("Resource not found", exception.Message);
    }

    private sealed record RequestRecord(string Method, string Path, string? Body);

    private sealed class RecordedRequestLog
    {
        public List<RequestRecord> Requests { get; } = new();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly RecordedRequestLog _log;
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(RecordedRequestLog log, Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _log = log;
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = null;
            if (request.Content is not null)
            {
                body = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            _log.Requests.Add(new RequestRecord(request.Method.Method, request.RequestUri!.AbsolutePath, body));
            return _responder(request);
        }
    }
}