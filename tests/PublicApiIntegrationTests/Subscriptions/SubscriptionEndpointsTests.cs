using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionEndpointsTests
{
    [TestMethod]
    public async Task SubscribeConcurrentlyAndReuseCustomerWithoutExposingAnotherShoppersSubscriptions()
    {
        using var maxio = new MaxioStub();
        using var app = CreateApplication(maxio);
        using var shopper = CreateClient(app);
        using var other = CreateClient(app);
        using var unauthorized = await shopper.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        await AuthenticateAsync(shopper, "demouser@microsoft.com");
        await AuthenticateAsync(other, "admin@microsoft.com");
        var plans = await shopper.GetFromJsonAsync<SubscriptionPlanDto[]>("/api/subscription-plans");
        CollectionAssert.AreEquivalent(new[] { "test-plus", "test-standard" }, plans!.Select(plan => plan.Handle).ToArray());
        Assert.AreEqual("CAD", plans[0].Currency);
        using var invalid = await PostAsync(shopper, "not-a-plan");
        Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CreateCalls);

        var responses = await Task.WhenAll(PostAsync(shopper, "test-plus"), PostAsync(shopper, "test-plus"));
        using var first = responses[0];
        using var second = responses[1];
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var subscription = await first.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(subscription, await second.Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual(3799L, subscription!.PriceInCents);
        Assert.AreEqual("trialing", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
        Assert.AreEqual(1, maxio.CreateCalls);

        using var alternate = await PostAsync(shopper, "test-standard");
        Assert.AreEqual(HttpStatusCode.Created, alternate.StatusCode);
        Assert.AreEqual(1, maxio.Customers.Count);
        var account = await shopper.GetFromJsonAsync<SubscriptionDto[]>("/api/my-subscriptions");
        Assert.AreEqual(2, account!.Length);
        Assert.AreEqual(0, (await other.GetFromJsonAsync<SubscriptionDto[]>("/api/my-subscriptions"))!.Length);
    }

    [TestMethod]
    public async Task AmbiguousCreateIsNotSentAgainAndCanBeReconciled()
    {
        using var maxio = new MaxioStub { FailAfterCreate = true, HideSubscription = true };
        using var app = CreateApplication(maxio);
        using var client = CreateClient(app);
        await AuthenticateAsync(client, "demouser@microsoft.com");
        using var unknown = await PostAsync(client, "test-plus");
        Assert.AreEqual(HttpStatusCode.BadGateway, unknown.StatusCode);
        using var pending = await PostAsync(client, "test-plus");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, pending.StatusCode);
        Assert.AreEqual(1, maxio.CreateCalls);

        maxio.HideSubscription = false;
        using var replay = await PostAsync(client, "test-plus");
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(1, maxio.CreateCalls);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static WebApplicationFactory<Program> CreateApplication(MaxioStub maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "stub",
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/prefix",
                ["Maxio:Subdomain"] = "not-used",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Authentication:JwtSigningKey"] = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            }));
            builder.ConfigureServices(services =>
            {
                var dbRoot = new InMemoryDatabaseRoot();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase("SubscriptionTests", dbRoot).Options);
                services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.RootElement.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string handle) =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle, userId = "untrusted", customerId = 3000 });

    private sealed class MaxioStub : HttpMessageHandler
    {
        public ConcurrentDictionary<string, Customer> Customers { get; } = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private readonly ConcurrentDictionary<string, long> _subscriptionOwners = new();
        private int _createCalls;
        public int CreateCalls => _createCalls;
        public bool FailAfterCreate { get; init; }
        public bool HideSubscription { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("stub:x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            var query = QueryHelpers.ParseQuery(uri.Query);
            switch (uri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Json(HttpStatusCode.OK, new { site = new { id = 110, currency = "CAD", relationship_invoicing_enabled = true } });
                case "/prefix/product_families/handle:test-family/products.json":
                    Assert.AreEqual("1", query["page"].ToString());
                    return Json(HttpStatusCode.OK, new[] { new { product = Product("test-plus") }, new { product = Product("test-standard") },
                        new { product = Product("test-card", card: true) }, new { product = Product("test-archive", archived: true) } });
                case "/prefix/customers.json" when request.Method == HttpMethod.Get:
                    return Json(HttpStatusCode.OK, Customers.TryGetValue(query["q"].ToString(), out var customer)
                        ? new[] { new { customer } } : Array.Empty<object>());
                case "/prefix/subscriptions/lookup.json":
                    return !HideSubscription && _subscriptions.TryGetValue(query["reference"].ToString(), out var existing)
                        ? Json(HttpStatusCode.OK, existing) : Json(HttpStatusCode.NotFound, "Not found");
                case "/prefix/subscriptions.json" when request.Method == HttpMethod.Post:
                    var id = Interlocked.Increment(ref _createCalls);
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var data = json.RootElement.GetProperty("subscription");
                        Assert.AreEqual("remittance", data.GetProperty("payment_collection_method").GetString());
                        Customer owner;
                        if (data.TryGetProperty("customer_id", out var customerId))
                        {
                            Assert.IsFalse(data.TryGetProperty("customer_attributes", out _));
                            owner = Customers.Values.Single(c => c.id == customerId.GetInt64());
                        }
                        else
                        {
                            var attrs = data.GetProperty("customer_attributes");
                            Assert.AreEqual("demouser@microsoft.com", attrs.GetProperty("email").GetString());
                            var reference = attrs.GetProperty("reference").GetString()!;
                            owner = new Customer(45, reference);
                            Assert.IsTrue(Customers.TryAdd(reference, owner));
                        }
                        var subscription = new { id, reference = data.GetProperty("reference").GetString()!, state = "trialing", currency = "CAD",
                            product_price_in_cents = 3799, next_assessment_at = "2030-02-01T00:00:00Z", customer = owner,
                            product = Product(data.GetProperty("product_handle").GetString()!) };
                        var wrapped = new { subscription };
                        Assert.IsTrue(_subscriptions.TryAdd(subscription.reference, wrapped));
                        _subscriptionOwners[subscription.reference] = owner.id;
                        return FailAfterCreate ? Json(HttpStatusCode.InternalServerError, new { }) : Json(HttpStatusCode.Created, wrapped);
                    }
                case "/prefix/customers/45/subscriptions.json":
                    return Json(HttpStatusCode.OK, _subscriptionOwners.Where(pair => pair.Value == 45).Select(pair => _subscriptions[pair.Key]).ToArray());
                default:
                    throw new AssertFailedException($"Unexpected Maxio request: {request.Method} {uri.AbsolutePath}");
            }
        }

        private static object Product(string handle, bool card = false, bool archived = false) => new
        {
            handle, name = handle, price_in_cents = 3999, interval = 1, interval_unit = "month", require_credit_card = card,
            archived_at = archived ? "2025-01-01T00:00:00Z" : null, product_family = new { handle = "test-family" }
        };

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
        public sealed record Customer(long id, string reference);
    }
}
