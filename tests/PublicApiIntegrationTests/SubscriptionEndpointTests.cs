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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task CatalogAndAccountRequireJwtAndLimitOffersAndOwnership()
    {
        var provider = new BillingStub();
        using var factory = Host(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        await Login(client);
        var plans = await client.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual(1, plans!.Plans.Count);
        Assert.AreEqual(29900L, plans.Plans[0].PriceInCents);
        Assert.IsFalse(plans.IsPartial);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "out-of-family")).StatusCode);
        Assert.AreEqual(0, provider.CustomerWrites);
        Assert.AreEqual(0, provider.SubscriptionWrites);
        var result = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.Created, result.StatusCode);
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(1, mine!.Subscriptions.Count);
        Assert.AreEqual(28700L, mine.Subscriptions[0].PriceInCents);
        Assert.AreEqual("active", mine.Subscriptions[0].State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), mine.Subscriptions[0].NextBillingAt);
        using var other = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(other, "admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsSendEachCreateOnce()
    {
        var provider = new BillingStub { HoldSubscription = true };
        using var factory = Host(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client);
        var first = Subscribe(client);
        await provider.SubscriptionEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe(client)).StatusCode);
        }
        finally { provider.AllowSubscription.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task CustomerConnectionLossIsRecoveredWithoutResending()
    {
        var provider = new BillingStub { LoseCustomerResponse = true };
        using var factory = Host(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task SubscriptionConnectionLossAndDelayedVisibilityRemainPendingWithoutResending()
    {
        var provider = new BillingStub { LoseSubscriptionResponse = true, HideSubscription = true };
        using var factory = Host(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe(client)).StatusCode);
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        CollectionAssert.AreEqual(new[] { "pro" }, new List<string>(mine!.PendingProductHandles));
        provider.HideSubscription = false;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task PartialCatalogDoesNotAuthorizeWrites()
    {
        var provider = new BillingStub { NeverEnds = true };
        using var factory = Host(provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client);
        Assert.IsTrue((await client.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans"))!.IsPartial);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(0, provider.CustomerWrites);
        Assert.AreEqual(0, provider.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> Host(BillingStub provider) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.invalid/gateway"
            }));
            var testId = Guid.NewGuid().ToString("N");
            builder.ConfigureServices(services =>
            {
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase("Catalog-" + testId).Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase("Identity-" + testId).Options);
                services.AddHttpClient("MaxioBilling").ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        });

    private static async Task Login(HttpClient client, string username = "demouser@microsoft.com") =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await ApiTokenHelper.GetTokenAsync(client, username));

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string handle = "pro") =>
        client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle });

    private sealed class BillingStub : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool HoldSubscription;
        public bool LoseSubscriptionResponse;
        public bool LoseCustomerResponse;
        public volatile bool HideSubscription;
        public bool NeverEnds;
        public TaskCompletionSource SubscriptionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private const string Product = """{"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","default_product_price_point_id":811,"require_credit_card":false}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.IsTrue(uri.AbsolutePath.StartsWith("/gateway/", StringComparison.Ordinal));
            var path = Uri.UnescapeDataString(uri.AbsolutePath)["/gateway".Length..];
            var query = Uri.UnescapeDataString(uri.Query);
            var reference = query.StartsWith("?reference=", StringComparison.Ordinal) ? query[11..] : null;
            if (request.Method == HttpMethod.Get)
                return path switch
                {
                    "/site.json" => Json("""{"site":{"id":15,"currency":"USD","test":true,"relationship_invoicing_enabled":true}}"""),
                    "/product_families/handle:test-family/products.json" => Json(NeverEnds || query.Contains("page=1&") || query.EndsWith("page=1") ? "[{\"product\":" + Product + "}]" : "[]"),
                    "/customers/lookup.json" => _customerReference is not null && _customerReference == reference ? Json(Customer()) : NotFound(),
                    "/subscriptions/lookup.json" => !HideSubscription && _subscriptionReference is not null && _subscriptionReference == reference ? Json(Subscription()) : NotFound(),
                    "/customers/43/subscriptions.json" => Json(_subscriptionReference is null || HideSubscription ? "[]" : "[" + Subscription() + "]"),
                    _ => throw new AssertFailedException($"Unexpected SDK route {path}")
                };

            Assert.AreEqual(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (path == "/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.RootElement.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _customerReference = customer.GetProperty("reference").GetString();
                if (LoseCustomerResponse)
                    throw new HttpRequestException("Connection reset after accepting customer");
                return Json(Customer(), HttpStatusCode.Created);
            }
            Assert.AreEqual("/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionWrites);
            var subscription = body.RootElement.GetProperty("subscription");
            Assert.AreEqual("pro", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(811, subscription.GetProperty("product_price_point_id").GetInt32());
            Assert.AreEqual(43, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Assert.IsFalse(subscription.TryGetProperty("payment_profile_attributes", out _));
            SubscriptionEntered.TrySetResult();
            if (HoldSubscription)
                await AllowSubscription.Task.WaitAsync(ct);
            _subscriptionReference = subscription.GetProperty("reference").GetString();
            if (LoseSubscriptionResponse)
                throw new HttpRequestException("Connection reset after accepting subscription");
            return Json(Subscription(), HttpStatusCode.Created);
        }

        private string Customer() => JsonSerializer.Serialize(new { customer = new { id = 43, reference = _customerReference } });
        private string Subscription() => "{\"subscription\":{\"id\":93,\"customer\":" +
            $$"""{"id":43,"reference":"{{_customerReference}}"}""" + ",\"product\":" + Product + ",\"reference\":\"" + _subscriptionReference +
            "\",\"currency\":\"USD\",\"product_price_in_cents\":28700,\"state\":\"active\",\"next_assessment_at\":\"2027-02-01T00:00:00Z\"}}";

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
    }
}
