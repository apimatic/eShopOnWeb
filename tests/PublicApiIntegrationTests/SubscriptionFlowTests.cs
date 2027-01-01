using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionFlowTests
{
    private static WebApplicationFactory<Program> Factory(FakeBilling billing) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseSetting("environment", "Development");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                var database = Guid.NewGuid().ToString();
                services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase(database));
                services.Configure<MaxioOptions>(o => { o.ApiKey = "test-key"; o.BaseUrl = "http://localhost/"; o.ProductFamilyHandle = "test-family"; });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => billing);
            });
        });

    private static async Task<HttpClient> Login(WebApplicationFactory<Program> factory, string username)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = "Pass@word1" });
        response.EnsureSuccessStatusCode();
        var auth = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth["token"]!.GetValue<string>());
        return client;
    }

    [TestMethod]
    public async Task EnrollmentIsIdempotentAndIsolated()
    {
        var billing = new FakeBilling();
        using var factory = Factory(billing);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/subscription-plans")).StatusCode);
        using var shopper = await Login(factory, "demouser@microsoft.com");
        using var other = await Login(factory, "admin@microsoft.com");
        var plans = JsonNode.Parse(await shopper.GetStringAsync("/api/subscription-plans"))!.AsArray();
        Assert.AreEqual("test-plan", plans[0]!["handle"]!.GetValue<string>());
        var requests = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "test-plan" })));
        Assert.IsTrue(requests.All(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.Conflict));
        var retry = await shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "test-plan" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        var mine = JsonNode.Parse(await shopper.GetStringAsync("/api/my-subscriptions"))!.AsArray();
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(2900L, mine[0]!["priceInCents"]!.GetValue<long>());
        Assert.AreEqual(0, JsonNode.Parse(await other.GetStringAsync("/api/my-subscriptions"))!.AsArray().Count);
        Assert.AreEqual(1, billing.SubscriptionPosts);
        Assert.AreEqual(1, billing.CustomerCount);
    }

    [TestMethod]
    public async Task UncertainFailureIsNotResubmitted()
    {
        var billing = new FakeBilling { FailSubscription = true };
        using var factory = Factory(billing);
        using var shopper = await Login(factory, "demouser@microsoft.com");
        for (var i = 0; i < 2; i++)
        {
            var result = await shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "test-plan" });
            Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
        }
        Assert.AreEqual(1, billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciled()
    {
        var billing = new FakeBilling { LoseCreateResponse = true };
        using var factory = Factory(billing);
        using var shopper = await Login(factory, "demouser@microsoft.com");
        var first = await shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "test-plan" });
        var retry = await shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "test-plan" });
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, billing.SubscriptionPosts);
        Assert.AreEqual(1, JsonNode.Parse(await shopper.GetStringAsync("/api/my-subscriptions"))!.AsArray().Count);
    }

    private sealed class FakeBilling : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private readonly ConcurrentDictionary<string, JsonObject> _subscriptions = new();
        private int _posts;
        public int SubscriptionPosts => _posts;
        public int CustomerCount => _customers.Count;
        public bool FailSubscription { get; init; }
        public bool LoseCreateResponse { get; init; }
        private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status) { Content = JsonContent.Create(value) };
        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (path == "/site.json") return Json(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (path.EndsWith("/products.json"))
                return Json(HttpStatusCode.OK, query["page"] == "1" ? new[] { new { product = new { name = "Test", handle = "test-plan", description = "", price_in_cents = 2900, interval = 1, interval_unit = "month", require_credit_card = false } } } : Array.Empty<object>());
            if (path == "/customers/lookup.json")
                return _customers.TryGetValue(query["reference"].ToString(), out var customerId) ? Json(HttpStatusCode.OK, new { customer = new { id = customerId, reference = query["reference"].ToString() } }) : NotFound();
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                var reference = body["customer"]!["reference"]!.GetValue<string>();
                if (!_customers.TryAdd(reference, 1)) return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "duplicate" } });
                return Json(HttpStatusCode.OK, new { customer = new { id = 1, reference } });
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref _posts);
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                var input = body["subscription"]!;
                await Task.Delay(200, cancellationToken);
                if (FailSubscription) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                var reference = input["reference"]!.GetValue<string>();
                var item = new JsonObject { ["id"] = 5, ["reference"] = reference, ["state"] = "active", ["currency"] = "USD", ["product_price_in_cents"] = 2900, ["current_period_ends_at"] = "2027-02-01T00:00:00Z", ["payment_collection_method"] = "remittance", ["product"] = new JsonObject { ["handle"] = "test-plan", ["name"] = "Test" }, ["customer"] = new JsonObject { ["reference"] = input["customer_reference"]!.GetValue<string>() } };
                _subscriptions[reference] = item;
                if (LoseCreateResponse) throw new HttpRequestException("Simulated lost response.");
                return Json(HttpStatusCode.OK, new { subscription = item });
            }
            if (path == "/subscriptions/lookup.json") return _subscriptions.TryGetValue(query["reference"].ToString(), out var found) ? Json(HttpStatusCode.OK, new { subscription = found }) : NotFound();
            if (path == "/subscriptions/5.json") return Json(HttpStatusCode.OK, new { subscription = _subscriptions.Values.Single() });
            if (path == "/customers/1/subscriptions.json") return Json(HttpStatusCode.OK, query["page"] == "1" ? _subscriptions.Values.Select(s => new { subscription = s }).ToArray() : Array.Empty<object>());
            return NotFound();
        }
    }
}
