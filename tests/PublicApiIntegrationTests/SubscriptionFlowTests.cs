using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task LostCreateResponseIsReconciledAndOtherUserCannotSeeIt()
    {
        var fake = new FakeMaxio { LoseCreateResponse = true };
        using var factory = Factory(fake);
        using var shopper = await Login(factory, "demouser@microsoft.com");
        using var other = await Login(factory, "admin@microsoft.com");
        var plans = await shopper.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        Assert.AreEqual("USD", plans[0].GetProperty("currency").GetString());
        Assert.AreEqual("remittance", plans[0].GetProperty("paymentCollectionMethod").GetString());
        var first = await shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        var retry = await shopper.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        var sub = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(101L, sub.GetProperty("id").GetInt64());
        Assert.AreEqual(1, fake.CreateCount);
        var mine = await shopper.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        var theirs = await other.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, theirs.GetArrayLength());
    }

    [TestMethod]
    public async Task ConcurrentRequestsReserveOnlyOneCreate()
    {
        var fake = new FakeMaxio { BlockCreate = true };
        using var factory = Factory(fake);
        using var client = await Login(factory, "demouser@microsoft.com");
        var first = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        await fake.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        fake.ReleaseCreate.SetResult();
        Assert.AreEqual(HttpStatusCode.OK, (await first).StatusCode);
        Assert.AreEqual(1, fake.CreateCount);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "unknown" })).StatusCode);
    }

    [TestMethod]
    public async Task PaymentRequiredPlanIsRejectedBeforeReservation()
    {
        var fake = new FakeMaxio { RequirePayment = true };
        using var factory = Factory(fake);
        using var client = await Login(factory, "demouser@microsoft.com");
        var rejected = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.AreEqual(0, fake.CreateCount);
        fake.RequirePayment = false;
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" })).StatusCode);
    }
    private static WebApplicationFactory<Program> Factory(FakeMaxio fake) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.Configure<MaxioOptions>(o => { o.ApiKey = "test-key"; o.Subdomain = "test"; o.ProductFamilyHandle = "family"; o.BaseUrl = fake.SiteUrl; });
        services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => fake);
    }));
    private static async Task<HttpClient> Login(WebApplicationFactory<Program> factory, string username)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = "Pass@word1" });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(auth.GetProperty("result").GetBoolean(), "Authentication failed for " + username);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
        return client;
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public string SiteUrl { get; } = "https://" + Guid.NewGuid().ToString("N") + ".example/";
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private long _nextCustomer;
        private string? _reference;
        private long _customerId;
        private int _count;
        public int CreateCount => _count;
        public bool LoseCreateResponse { get; init; }
        public bool BlockCreate { get; init; }
        public bool RequirePayment { get; set; }
        public TaskCompletionSource CreateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(value) };
        private static string Query(Uri uri) => Uri.UnescapeDataString(uri.Query.Split('=', 2)[1]);
        private object Subscription() => new { subscription = new { id = 101, reference = _reference, state = "active", product_price_in_cents = 2900, currency = "USD", current_period_ends_at = "2027-01-25T00:00:00Z", payment_collection_method = "remittance", balance_in_cents = 2900, customer = new { id = _customerId }, product = new { handle = "plan", name = "Plan", interval = 1, interval_unit = "month" } } };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (path.EndsWith("/products.json")) return Json(new[] { new { product = new { handle = "plan", name = "Plan", price_in_cents = 2900, interval = 1, interval_unit = "month", require_credit_card = RequirePayment } } });
            if (path == "/customers/lookup.json") return _customers.TryGetValue(Query(request.RequestUri), out var id) ? Json(new { customer = new { id } }) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/customers.json")
            {
                var json = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                var reference = json.GetProperty("customer").GetProperty("reference").GetString()!;
                var id = _customers.GetOrAdd(reference, _ => Interlocked.Increment(ref _nextCustomer));
                return Json(new { customer = new { id, reference } });
            }
            if (path == "/subscriptions/lookup.json") return _reference != null && Query(request.RequestUri) == _reference ? Json(Subscription()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/subscriptions.json")
            {
                Interlocked.Increment(ref _count);
                var json = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                var subscription = json.GetProperty("subscription");
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                var reference = subscription.GetProperty("reference").GetString();
                var customerId = subscription.GetProperty("customer_id").GetInt64();
                CreateStarted.TrySetResult();
                if (BlockCreate) await ReleaseCreate.Task.WaitAsync(cancellationToken);
                _customerId = customerId; _reference = reference;
                if (LoseCreateResponse) throw new HttpRequestException("Simulated lost response");
                return Json(Subscription(), HttpStatusCode.Created);
            }
            if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json")) return Json(_reference != null && path.Split('/')[2] == _customerId.ToString() ? new[] { Subscription() } : Array.Empty<object>());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}


