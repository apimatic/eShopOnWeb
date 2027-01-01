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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(o =>
                {
                    o.ApiKey = "test-key";
                    o.Subdomain = null;
                    o.ProductFamilyHandle = "demo-family";
                    o.BaseUrl = "https://billing.invalid/prefix";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task FailsClosedIfMaxioReturnsAnotherCustomersSubscription()
    {
        await LoginAsync();
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithAuthenticationCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task FiltersPlansAndRejectsUntrustedFieldsBeforeEnrollment()
    {
        await LoginAsync();
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());
        Assert.AreEqual(1450, plan.GetProperty("priceInCents").GetInt32());

        var spoofed = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly", userId = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoofed.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        foreach (var handle in new[] { "archived", "hidden", "card", "unknown" })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        }

        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksReturnOneEnrollmentAndReadCurrentStateOnlyForOwner()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(92, result.GetProperty("subscription").GetProperty("id").GetInt32());
        }

        _billing.State = "past_due";
        var item = (await MineAsync()).EnumerateArray().Single();
        Assert.AreEqual("past_due", item.GetProperty("state").GetString());
        Assert.AreEqual(1450, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(2030, item.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesConflictUsingCustomerSubscriptions()
    {
        _billing.Conflict = true;
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ProviderFailureDoesNotLeakResponseOrCauseBlindRetry()
    {
        _billing.Fail = true;
        await LoginAsync();
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _billing.Fail = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var jwt = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<JsonElement> MineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool Conflict;
        public bool Fail;
        public bool WrongOwner;
        public string State = "active";
        private string? _reference;
        private string? _customerToken;
        private static readonly object Family = new { handle = "demo-family", id = 83 };
        private object Customer => new { id = 74, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 92, state = State, currency = "EUR", next_assessment_at = "2030-01-01T00:00:00Z",
                customer = WrongOwner ? new { id = 75 } : Customer, product = Product("monthly")
            }
        };

        private static object Product(string handle) => new
        {
            handle, name = "Demo", price_in_cents = 1450, interval = 1, interval_unit = "month",
            product_family = handle == "hidden" ? new { handle = "other", id = 2 } : Family,
            require_credit_card = handle == "card",
            archived_at = handle == "archived" ? "2021-03-01T00:00:00Z" : null
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")),
                request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/prefix/product_families.json" => Json(new[] { new { product_family = Family } }),
                    "/prefix/product_families/83/products.json" => Json(new[] { "monthly", "archived", "hidden", "card" }
                        .Select(name => new { product = Product(name) })),
                    "/prefix/site.json" => Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } }),
                    "/prefix/customers/lookup.json" => _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound),
                    "/prefix/customers/74/subscriptions.json" => Json(SubscriptionWrites == 0 && !WrongOwner
                        ? Array.Empty<object>() : new[] { Subscription }),
                    _ => throw new AssertFailedException(path)
                };
            }

            var data = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var token = data.GetProperty("uniqueness_token").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(token));
            await Task.Delay(20, ct);
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = data.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                _customerToken = token;
                return Json(new { customer = Customer });
            }

            Assert.AreEqual("/prefix/subscriptions.json", path);
            Assert.AreNotEqual(_customerToken, token);
            var subscription = data.GetProperty("subscription");
            Assert.AreEqual(74, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref SubscriptionWrites);
            if (Fail)
            {
                return Json(new { errors = "sensitive" }, HttpStatusCode.ServiceUnavailable);
            }
            return Conflict ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
