using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public sealed class SubscriptionBillingEndpointTests
{
    [TestMethod]
    public async Task SubscribeReconcilesLostCreateResponsesAndSameKeyReplayDoesNotWriteAgain()
    {
        var maxio = new MaxioTransportDropHandler();
        using var application = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddHttpClient("MaxioAdvancedBillingClient")
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            ApiTokenHelper.GetNormalUserToken());

        using var plans = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode, await plans.Content.ReadAsStringAsync());
        using (var plansJson = JsonDocument.Parse(await plans.Content.ReadAsStringAsync()))
        {
            Assert.AreEqual("basic-plan", plansJson.RootElement.GetProperty("plans")[0].GetProperty("handle").GetString());
        }

        var idempotencyKey = Guid.NewGuid().ToString();
        using var subscriptionRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions")
        {
            Content = new StringContent("{\"productHandle\":\"basic-plan\"}", Encoding.UTF8, "application/json")
        };
        subscriptionRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        using var created = await client.SendAsync(subscriptionRequest);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using (var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            Assert.AreEqual("active", createdJson.RootElement.GetProperty("state").GetString());
            Assert.AreEqual("basic-plan", createdJson.RootElement.GetProperty("productHandle").GetString());
            Assert.AreEqual(29m, createdJson.RootElement.GetProperty("price").GetDecimal());
        }

        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions")
        {
            Content = new StringContent("{\"productHandle\":\"basic-plan\"}", Encoding.UTF8, "application/json")
        };
        replayRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        using var replay = await client.SendAsync(replayRequest);
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(1, maxio.CustomerCreateCount);
        Assert.AreEqual(1, maxio.SubscriptionCreateCount);
        Assert.IsTrue(maxio.SubscriptionHadFutureNextBillingAt);

        using var mine = await client.GetAsync("/api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        using var mineJson = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        Assert.AreEqual(1, mineJson.RootElement.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual("active", mineJson.RootElement.GetProperty("subscriptions")[0].GetProperty("state").GetString());
    }
}

internal sealed class MaxioTransportDropHandler : HttpMessageHandler
{
    private const string CustomerJson = "{\"customer\":{\"id\":5001,\"reference\":\"__REFERENCE__\"}}";
    private const string SubscriptionJson = "{\"subscription\":{\"id\":6001,\"reference\":\"__REFERENCE__\",\"state\":\"active\",\"currency\":\"USD\",\"product_price_in_cents\":2900,\"current_period_ends_at\":\"2027-01-29T00:00:00Z\",\"next_assessment_at\":\"2027-01-29T00:00:00Z\",\"product\":{\"id\":71,\"handle\":\"basic-plan\",\"name\":\"Basic Plan\"}}}";

    private string? _customerResponse;
    private string? _subscriptionResponse;
    private bool _dropCustomerResponse = true;
    private bool _dropSubscriptionResponse = true;

    public int CustomerCreateCount { get; private set; }
    public int SubscriptionCreateCount { get; private set; }
    public bool SubscriptionHadFutureNextBillingAt { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;

        if (request.Method == HttpMethod.Get && path == "/product_families.json")
        {
            return Json(HttpStatusCode.OK, "[{\"product_family\":{\"id\":42,\"handle\":\"integration-test-family\",\"name\":\"Test Plans\"}}]");
        }

        if (request.Method == HttpMethod.Get && path == "/product_families/42/products.json")
        {
            return Json(HttpStatusCode.OK, "[{\"product\":{\"id\":71,\"handle\":\"basic-plan\",\"name\":\"Basic Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            return _customerResponse is null ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, _customerResponse);
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            CustomerCreateCount++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
            _customerResponse = CustomerJson.Replace("__REFERENCE__", JsonEncodedText.Encode(reference!).ToString(), StringComparison.Ordinal);
            if (_dropCustomerResponse)
            {
                _dropCustomerResponse = false;
                throw new HttpRequestException("Simulated connection loss after Maxio accepted customer creation.");
            }

            return Json(HttpStatusCode.Created, _customerResponse);
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            SubscriptionCreateCount++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var subscription = body.RootElement.GetProperty("subscription");
            var reference = subscription.GetProperty("reference").GetString();
            SubscriptionHadFutureNextBillingAt =
                subscription.TryGetProperty("next_billing_at", out var nextBillingAt) &&
                nextBillingAt.GetDateTimeOffset() > DateTimeOffset.UtcNow;
            _subscriptionResponse = SubscriptionJson.Replace("__REFERENCE__", JsonEncodedText.Encode(reference!).ToString(), StringComparison.Ordinal);
            if (_dropSubscriptionResponse)
            {
                _dropSubscriptionResponse = false;
                throw new HttpRequestException("Simulated connection loss after Maxio accepted subscription creation.");
            }

            return Json(HttpStatusCode.Created, _subscriptionResponse);
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            return _subscriptionResponse is null ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, _subscriptionResponse);
        }

        if (request.Method == HttpMethod.Get && path == "/customers/5001/subscriptions.json")
        {
            return Json(HttpStatusCode.OK, _subscriptionResponse is null ? "[]" : "[" + _subscriptionResponse + "]");
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
