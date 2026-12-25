using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task SignupRecoversFromDuplicateReferencesAndListsOnlyTheAuthenticatedCustomersSubscriptions()
    {
        using var maxio = new FakeMaxio();
        using var app = StartApp(maxio);
        using var buyer = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var other = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        foreach (var path in new[] { "api/subscription-plans", "api/my-subscriptions" })
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await buyer.GetAsync(path)).StatusCode);
        }
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await buyer.PostAsJsonAsync("api/subscriptions", new SubscribeRequest())).StatusCode);
        Assert.AreEqual(0, maxio.Calls);

        await AuthenticateAsync(buyer, "demouser@microsoft.com");
        await AuthenticateAsync(other, "admin@microsoft.com");
        var plans = await buyer.GetFromJsonAsync<SubscriptionPlan[]>("api/subscription-plans");
        Assert.IsNotNull(plans);
        Assert.AreEqual(1, plans.Length);
        Assert.AreEqual("test-pro", plans[0].Handle);
        Assert.AreEqual("CAD", plans[0].Currency);
        Assert.AreEqual(0, (await buyer.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions"))!.Length);

        var unavailable = await buyer.PostAsJsonAsync("api/subscriptions", new { planHandle = "requires-card" });
        Assert.AreEqual(HttpStatusCode.NotFound, unavailable.StatusCode);
        var missingName = await buyer.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missingName.StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);

        var request = new { planHandle = "test-pro", firstName = "Test", lastName = "Shopper", email = "ignored@example.invalid" };
        var responses = await Task.WhenAll(buyer.PostAsJsonAsync("api/subscriptions", request),
            buyer.PostAsJsonAsync("api/subscriptions", request));
        foreach (var response in responses)
        {
            using (response)
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var subscription = await response.Content.ReadFromJsonAsync<ShopperSubscription>();
                Assert.IsNotNull(subscription);
                Assert.AreEqual(456L, subscription.Id);
                Assert.AreEqual(1599L, subscription.PriceInCents); // Subscription price, not the current catalog price.
                Assert.AreEqual("active", subscription.State);
                Assert.AreEqual(DateTimeOffset.Parse("2030-01-01T00:00:00Z"), subscription.NextBillingDate);
            }
        }

        using var replay = await buyer.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
        Assert.AreEqual(456L, (await buyer.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions"))![0].Id);
        Assert.AreEqual(0, (await other.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions"))!.Length);
    }

    [TestMethod]
    public async Task RejectsLiveSiteWritesInDevelopment()
    {
        using var maxio = new FakeMaxio { TestSite = false };
        using var app = StartApp(maxio);
        using var buyer = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(buyer, "demouser@microsoft.com");
        using var response = await buyer.PostAsJsonAsync("api/subscriptions",
            new { planHandle = "test-pro", firstName = "Test", lastName = "Shopper" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);
    }

    private static WebApplicationFactory<Program> StartApp(FakeMaxio maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = maxio.FakeApiKey,
                ["Maxio:Subdomain"] = "not-the-base-address",
                ["Maxio:ProductFamilyHandle"] = "sample-family",
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/mock/advanced"
            }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });

    private static async Task AuthenticateAsync(HttpClient client, string email)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate",
            new { username = email, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private const string BaseUrl = "https://billing.example.invalid/mock/advanced/";
        private readonly object _gate = new();
        private string? _customerReference;
        private string? _subscriptionReference;
        private bool _reportPending = true;
        private static readonly object Product = new { handle = "test-pro", name = "Pro", price_in_cents = 1600, interval = 1, interval_unit = "month" };

        public string FakeApiKey { get; } = Guid.NewGuid().ToString("N");
        public bool TestSite { get; init; } = true;
        public int Calls { get; private set; }
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        private object Customer => new { id = 123, reference = _customerReference };
        private object Subscription(string state = "active") => new { subscription = new { id = 456, state, currency = "CAD", product_price_in_cents = 1599,
            next_assessment_at = state == "pending" ? null : "2030-01-01T00:00:00Z", product = Product, customer = Customer, reference = _subscriptionReference } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Assert.IsTrue(url.StartsWith(BaseUrl, StringComparison.Ordinal));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(FakeApiKey + ":x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            var path = url[BaseUrl.Length..];
            using var json = request.Content is null ? null : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            lock (_gate)
            {
                Calls++;
                if (path == "site.json" && request.Method == HttpMethod.Get)
                {
                    return Respond(new { site = new { test = TestSite, currency = "CAD" } });
                }
                if (path == "product_families/handle:sample-family/products.json?page=1&per_page=200" && request.Method == HttpMethod.Get)
                {
                    return Respond(new object[] { new { product = Product }, new { product = new { handle = "requires-card", name = "Card only", require_credit_card = true,
                        price_in_cents = 100, interval = 1, interval_unit = "month" } } });
                }
                if (path.StartsWith("customers/lookup.json?reference=", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                {
                    return _customerReference is not null && path.EndsWith("=" + _customerReference, StringComparison.Ordinal)
                        ? Respond(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                }
                if (path == "customers.json" && request.Method == HttpMethod.Post)
                {
                    var payload = json!.RootElement.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", payload.GetProperty("email").GetString());
                    Assert.AreEqual("Test", payload.GetProperty("first_name").GetString());
                    Assert.AreEqual("Shopper", payload.GetProperty("last_name").GetString());
                    if (_customerReference is null)
                    {
                        CustomerCreates++;
                        _customerReference = payload.GetProperty("reference").GetString();
                        Assert.IsTrue(_customerReference!.StartsWith("eshop-customer-", StringComparison.Ordinal));
                    }
                    // Simulate another writer winning immediately before this create.
                    return Respond(new { errors = new[] { "Reference has already been taken" } }, HttpStatusCode.UnprocessableEntity);
                }
                if (path.StartsWith("subscriptions/lookup.json?reference=", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                {
                    if (_subscriptionReference is null || !path.EndsWith("=" + _subscriptionReference, StringComparison.Ordinal))
                    {
                        return new(HttpStatusCode.NotFound);
                    }
                    var subscription = Subscription(_reportPending ? "pending" : "active");
                    _reportPending = false;
                    return Respond(subscription);
                }
                if (path == "subscriptions.json" && request.Method == HttpMethod.Post)
                {
                    var payload = json!.RootElement.GetProperty("subscription");
                    Assert.AreEqual(123L, payload.GetProperty("customer_id").GetInt64());
                    Assert.AreEqual("test-pro", payload.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", payload.GetProperty("payment_collection_method").GetString());
                    if (_subscriptionReference is null)
                    {
                        SubscriptionCreates++;
                        _subscriptionReference = payload.GetProperty("reference").GetString();
                        Assert.AreEqual("eshop-plan-123-test-pro", _subscriptionReference);
                    }
                    return Respond(new { errors = new[] { "Reference has already been taken" } }, HttpStatusCode.UnprocessableEntity);
                }
                if (path == "customers/123/subscriptions.json" && request.Method == HttpMethod.Get)
                {
                    return Respond(new[] { Subscription() });
                }
                throw new InvalidOperationException("Unexpected Maxio operation.");
            }
        }

        private static HttpResponseMessage Respond(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
