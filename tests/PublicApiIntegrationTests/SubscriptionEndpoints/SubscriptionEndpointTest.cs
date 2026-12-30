using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTest
{
    [TestMethod]
    public async Task RecoversEnrollmentCreatedByAnotherRequestAndScopesReadToTheShopper()
    {
        using var maxio = new ConcurrentEnrollmentHandler();
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "unused-by-test-handler",
                ["Maxio:BaseUrl"] = "https://maxio.invalid/billing",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));
            web.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using var anonymous = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await AuthenticateAsync(client, "demouser@microsoft.com");
        var plans = await client.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.AreEqual("test-plan", plans![0].Handle);
        Assert.AreEqual("EUR", plans[0].Currency);

        using var response = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var subscription = await response.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(73L, subscription!.Id);
        Assert.AreEqual(2900L, subscription.PriceInCents);
        Assert.AreEqual("EUR", subscription.Currency);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), subscription.NextBillingAt);

        using var replay = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription, await replay.Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        CollectionAssert.AreEqual(new[] { subscription }, await client.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"));
        await AuthenticateAsync(client, "admin@microsoft.com");
        CollectionAssert.AreEqual(Array.Empty<ShopperSubscription>(), await client.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"));
    }

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private sealed class ConcurrentEnrollmentHandler : HttpMessageHandler
    {
        private static readonly object Product = new
        {
            handle = "test-plan", name = "Test Plan", price_in_cents = 2900,
            interval = 1, interval_unit = "month", require_credit_card = false
        };

        private string? _customerReference;
        private string? _subscriptionReference;
        private bool _subscriptionVisible;

        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("maxio.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (uri.AbsolutePath)
            {
                case "/billing/site.json":
                    return Ok(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case "/billing/product_families/handle:test-family/products.json":
                    return Ok(new[] { new { product = Product } });
                case "/billing/customers/lookup.json":
                    return uri.Query == $"?reference={_customerReference}"
                        ? Ok(new { customer = Customer() })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/billing/customers.json":
                    CustomerWrites++;
                    _customerReference = (await BodyAsync(request, "customer", cancellationToken)).GetProperty("reference").GetString();
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                case "/billing/subscriptions/lookup.json":
                    if (uri.Query != $"?reference={_subscriptionReference}")
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    if (!_subscriptionVisible)
                    {
                        _subscriptionVisible = true;
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    return Ok(Subscription());
                case "/billing/subscriptions.json":
                    SubscriptionWrites++;
                    var body = await BodyAsync(request, "subscription", cancellationToken);
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual("test-plan", body.GetProperty("product_handle").GetString());
                    Assert.AreEqual(42L, body.GetProperty("customer_id").GetInt64());
                    _subscriptionReference = body.GetProperty("reference").GetString();
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                case "/billing/customers/42/subscriptions.json":
                    return Ok(new[] { Subscription() });
                default:
                    throw new InvalidOperationException($"Unexpected fixture path {uri.AbsolutePath}");
            }
        }

        private object Customer() => new { id = 42, reference = _customerReference };

        private object Subscription() => new
        {
            subscription = new
            {
                id = 73, reference = _subscriptionReference, state = "active", product = Product,
                customer = Customer(), currency = "EUR", product_price_in_cents = 2900,
                next_assessment_at = "2027-02-01T00:00:00Z"
            }
        };

        private static async Task<JsonElement> BodyAsync(HttpRequestMessage request, string root, CancellationToken cancellationToken) =>
            (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken)).GetProperty(root);

        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    }
}
