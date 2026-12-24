using System;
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
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = _maxio.Key;
                options.Subdomain = "";
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ProductFamilyHandle = "test-family";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var login = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var result = await login.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "standard") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, userId = "intruder", email = "spoof@example.org", customerId = 999 });

    private async Task<SubscriptionDetails[]> MineAsync()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        return result.GetProperty("subscriptions").Deserialize<SubscriptionDetails[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [TestMethod]
    public async Task AnonymousRequestsNeverReachBilling()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task OnlyAvailablePlansCanBePurchased()
    {
        await LoginAsync();
        var catalog = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = catalog.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("standard", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1599, plan.GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "  ", "archived", "outside", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndReadsLiveStateOnlyForOwner()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).Length);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(123, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(1299, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T00:00:00Z"), subscription.GetProperty("nextBillingAt").GetDateTimeOffset());
        }
        _maxio.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync()).Single().State);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Length);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSubscriptionResponseWithoutReposting()
    {
        await LoginAsync();
        _maxio.SimulateRace = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(123L, (await MineAsync()).Single().Id);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task IncompleteSubscriptionDoesNotTriggerAnotherEnrollment()
    {
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _maxio.MissingFamily = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RateLimitPausesCallsAndDoesNotLeakProviderResponse()
    {
        await LoginAsync();
        _maxio.Throttled = true;
        var result = await _client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(1, _maxio.Requests);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public string Key { get; } = Guid.NewGuid().ToString();
        public int Requests, CustomerPosts, SubscriptionPosts;
        public string State = "active";
        public bool SimulateRace, Throttled, MissingFamily;
        private string? _reference;
        private object Customer => new { id = 42, reference = _reference };
        private static object Product(string handle = "standard", string family = "test-family", string? archived = null) => new
        {
            handle, name = "Standard", price_in_cents = 1599, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 123, customer = Customer, product = MissingFamily ? new { handle = "standard" } : Product(),
                product_price_in_cents = 1299, state = State,
                next_assessment_at = "2030-03-01T00:00:00Z", current_period_ends_at = "2030-04-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")), request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            if (Throttled) return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.TooManyRequests);

            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:test-family/products.json":
                    return Json(new[] { new { product = Product() }, new { product = Product("outside", "other") },
                        new { product = Product("archived", archived: "2024-01-01T00:00:00Z") } });
                case "GET /prefix/customers/lookup.json":
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerPosts);
                    var creation = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    Assert.IsFalse(string.IsNullOrEmpty(creation.GetProperty("uniqueness_token").GetString()));
                    var customer = creation.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(_reference!.Contains("intruder"));
                    return SimulateRace ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer }, HttpStatusCode.Created);
                case "GET /prefix/customers/42/subscriptions.json":
                    return Json(SubscriptionPosts == 0 ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionPosts);
                    var signup = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    Assert.IsFalse(string.IsNullOrEmpty(signup.GetProperty("uniqueness_token").GetString()));
                    var subscription = signup.GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("standard", subscription.GetProperty("product_handle").GetString());
                    if (SimulateRace) throw new TaskCanceledException();
                    return Json(Subscription, HttpStatusCode.Created);
                case "GET /prefix/subscriptions/123.json":
                    return Json(Subscription);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
