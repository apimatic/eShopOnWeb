using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private const string FamilyHandle = "eshop-subscribe";

    private static MaxioSubscriptionService CreateService(FakeHttpMessageHandler handler, string? familyHandle = FamilyHandle,
        string? paymentCollectionMethod = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://test.chargify.com/") };
        httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")));
        var client = new MaxioBillingClient(httpClient);
        var options = Options.Create(new MaxioOptions
        {
            ProductFamilyHandle = familyHandle,
            PaymentCollectionMethod = paymentCollectionMethod
        });
        return new MaxioSubscriptionService(client, options, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static HttpResponseMessage ProductsJson(params string[] productEnvelopes)
        => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "[" + string.Join(",", productEnvelopes) + "]");

    private const string ProProductJson =
        """{"product":{"id":55,"name":"Pro Plan","handle":"eshop-pro","product_family":{"id":10,"handle":"eshop-subscribe"}}}""";

    private const string BasicProductJson =
        """{"product":{"id":56,"name":"Basic Plan","handle":"basic-plan","product_family":{"id":10,"handle":"eshop-subscribe"}}}""";

    private const string OtherFamilyProductJson =
        """{"product":{"id":57,"name":"Other","handle":"other","product_family":{"id":11,"handle":"some-other-family"}}}""";

    private const string ArchivedProductJson =
        """{"product":{"id":58,"name":"Old Pro","handle":"old-pro","archived_at":"2024-01-01T00:00:00-05:00","product_family":{"id":10,"handle":"eshop-subscribe"}}}""";

    private static HttpResponseMessage PricePointsJson(string pricePointJson)
        => FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"price_points":[%s]}""".Replace("%s", pricePointJson));

    private const string ProPricePointJson =
        """{"id":500,"name":"Monthly","handle":"monthly","price_in_cents":29900,"interval":1,"interval_unit":"month","product_id":55}""";

    [Fact]
    public async Task GetPlans_FiltersByConfiguredFamilyAndExcludesArchived()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/products.json")
            {
                return ProductsJson(ProProductJson, BasicProductJson, OtherFamilyProductJson, ArchivedProductJson);
            }

            if (request.RequestUri.AbsolutePath.StartsWith("/products/55/price_points", StringComparison.Ordinal))
            {
                return PricePointsJson(ProPricePointJson);
            }

            if (request.RequestUri.AbsolutePath.StartsWith("/products/56/price_points", StringComparison.Ordinal))
            {
                return PricePointsJson("""{"id":501,"name":"Monthly","handle":"monthly","price_in_cents":2900,"interval":1,"interval_unit":"month","product_id":56}""");
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler);

        var plans = await service.GetPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("eshop-pro", plans[0].Product.Handle);
        Assert.Equal("basic-plan", plans[1].Product.Handle);
        Assert.Single(plans[0].PricePoints);
        Assert.Equal(29900, plans[0].PricePoints[0].PriceInCents);
    }

    [Fact]
    public async Task GetPlans_ThrowsWhenFamilyHandleNotConfigured()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.NotFound());
        var service = CreateService(handler, familyHandle: null);

        await Assert.ThrowsAsync<MaxioConfigurationException>(() => service.GetPlansAsync());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscriptionWhenNew()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return FakeHttpMessageHandler.NotFound();
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """{"customer":{"id":42,"reference":"demo-user","email":"demo@example.com"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/products/handle/eshop-pro.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """{"product":{"id":55,"name":"Pro Plan","handle":"eshop-pro"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/42/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "[]");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.Created,
                    """{"subscription":{"id":101,"state":"active","product_price_in_cents":29900,"product":{"id":55,"name":"Pro Plan","handle":"eshop-pro"}}}""");
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler);

        var outcome = await service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductHandle: "eshop-pro"));

        Assert.True(outcome.Created);
        Assert.Equal(101, outcome.Subscription.Id);

        var customerPost = AssertSingle(handler.RequestBodies
            .Select((body, i) => (body, request: handler.Requests[i]))
            .Where(x => x.request.Method == HttpMethod.Post && x.request.RequestUri!.AbsolutePath == "/customers.json")
            .Select(x => x.body));
        Assert.Contains("\"reference\":\"demo-user\"", customerPost);

        var subscriptionPost = AssertSingle(handler.RequestBodies
            .Select((body, i) => (body, request: handler.Requests[i]))
            .Where(x => x.request.Method == HttpMethod.Post && x.request.RequestUri!.AbsolutePath == "/subscriptions.json")
            .Select(x => x.body));
        Assert.Contains("\"customer_id\":42", subscriptionPost);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionPost);
        // The flow collects no payment method, so subscriptions default to remittance billing.
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionPost);
    }

    [Fact]
    public async Task Subscribe_UsesConfiguredPaymentCollectionMethod()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"demo-user"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/products/handle/eshop-pro.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"product":{"id":55,"handle":"eshop-pro"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/42/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "[]");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.Created, """{"subscription":{"id":104,"state":"active"}}""");
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler, paymentCollectionMethod: "automatic");

        await service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductHandle: "eshop-pro"));

        var body = AssertSingle(handler.RequestBodies
            .Select((b, i) => (b, r: handler.Requests[i]))
            .Where(x => x.r.Method == HttpMethod.Post && x.r.RequestUri!.AbsolutePath == "/subscriptions.json")
            .Select(x => x.b));
        Assert.Contains("\"payment_collection_method\":\"automatic\"", body);
    }

    [Fact]
    public async Task Subscribe_IsIdempotent_WhenLiveSubscriptionAlreadyExists()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """{"customer":{"id":42,"reference":"demo-user"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/products/handle/eshop-pro.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """{"product":{"id":55,"name":"Pro Plan","handle":"eshop-pro"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/42/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """[{"subscription":{"id":101,"state":"active","product":{"id":55,"handle":"eshop-pro"}}}]""");
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler);

        var outcome = await service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductHandle: "eshop-pro"));

        Assert.False(outcome.Created);
        Assert.Equal(101, outcome.Subscription.Id);
        // No subscription was created a second time.
        Assert.DoesNotContain(handler.Requests, r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json");
    }

    [Fact]
    public async Task Subscribe_CreatesNewSubscription_AfterPreviousOneWasCanceled()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"demo-user"}}""");
            }

            if (request.Method == HttpMethod.Get && (path == "/products/handle/eshop-pro.json" || path == "/products/55.json"))
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"product":{"id":55,"handle":"eshop-pro"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/42/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """[{"subscription":{"id":101,"state":"canceled","canceled_at":"2026-01-01T00:00:00-05:00","product":{"id":55,"handle":"eshop-pro"}}}]""");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.Created,
                    """{"subscription":{"id":102,"state":"active","product":{"id":55,"handle":"eshop-pro"}}}""");
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler);

        var outcome = await service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductId: 55));

        Assert.True(outcome.Created);
        Assert.Equal(102, outcome.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_ThrowsWhenPlanUnknown()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.NotFound());
        var service = CreateService(handler);

        await Assert.ThrowsAsync<MaxioPlanNotFoundException>(() => service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductHandle: "no-such-plan")));
    }

    [Fact]
    public async Task Subscribe_ResolvesPricePointHandleAndPinsItOnCreate()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"demo-user"}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/products/handle/eshop-pro.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"product":{"id":55,"handle":"eshop-pro"}}""");
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/products/55/price_points", StringComparison.Ordinal))
            {
                return PricePointsJson(ProPricePointJson);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/42/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "[]");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.Created,
                    """{"subscription":{"id":103,"state":"active","product_price_point_id":500,"product":{"id":55,"handle":"eshop-pro"}}}""");
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler);

        var outcome = await service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductHandle: "eshop-pro", PricePointHandle: "monthly"));

        Assert.True(outcome.Created);
        var body = AssertSingle(handler.RequestBodies
            .Select((b, i) => (b, r: handler.Requests[i]))
            .Where(x => x.r.Method == HttpMethod.Post && x.r.RequestUri!.AbsolutePath == "/subscriptions.json")
            .Select(x => x.b));
        Assert.Contains("\"product_price_point_handle\":\"monthly\"", body);
    }

    [Fact]
    public async Task Subscribe_ThrowsWhenPricePointUnknown()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/products/handle/eshop-pro.json")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"product":{"id":55,"handle":"eshop-pro"}}""");
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/products/55/price_points", StringComparison.Ordinal))
            {
                return PricePointsJson(ProPricePointJson);
            }

            return FakeHttpMessageHandler.NotFound();
        });
        var service = CreateService(handler);

        await Assert.ThrowsAsync<MaxioPlanNotFoundException>(() => service.SubscribeAsync(new SubscribeCommand(
            "demo-user", "demo@example.com", "Demo", "User", ProductHandle: "eshop-pro", PricePointHandle: "yearly")));
    }

    [Fact]
    public async Task GetCustomerSubscriptions_ReturnsEmptyWhenNoCustomerExists()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.NotFound());
        var service = CreateService(handler);

        var subscriptions = await service.GetCustomerSubscriptionsAsync("never-subscribed");

        Assert.Empty(subscriptions);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/customers/lookup.json", request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetCustomerSubscriptions_ListsWhenCustomerExists()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/customers/lookup.json"
                ? FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"demo-user"}}""")
                : FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """[{"subscription":{"id":101,"state":"active","product":{"id":55,"handle":"eshop-pro"}}}]"""));
        var service = CreateService(handler);

        var subscriptions = await service.GetCustomerSubscriptionsAsync("demo-user");

        Assert.Single(subscriptions);
        Assert.Equal(101, subscriptions[0].Id);
    }

    private static T AssertSingle<T>(IEnumerable<T> source)
    {
        var items = source.ToList();
        Assert.Single(items);
        return items[0];
    }
}