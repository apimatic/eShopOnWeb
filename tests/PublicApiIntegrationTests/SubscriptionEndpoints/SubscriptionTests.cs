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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Shopper = "demouser@microsoft.com";
    private const string Subscribe = "/api/subscriptions";
    private const string Account = "/api/my-subscriptions";
    private const string Plans = "/api/subscription-plans";
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.BaseUrl = "https://billing.invalid/test-prefix";
                options.ApiKey = "fake-key";
                options.ProductFamilyHandle = "test-family";
            });
            services.AddHttpClient<ISubscriptionBilling, MaxioBilling>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task Login(string username = Shopper)
    {
        using var response = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        await Login();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Account)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "standard" })).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task ValidatesTheLiveFamilyBeforeCreatingACustomer()
    {
        await Login();
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("standard", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1250, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plans[0].GetProperty("currency").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "standard", customerId = 12 })).StatusCode);
        foreach (var productHandle in new[] { "unknown", "outside", "archived", "card-only" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(Subscribe, new { productHandle })).StatusCode);
        Assert.AreEqual(0, _maxio.Writes);
    }

    [TestMethod]
    public async Task EnrollsOnceAndReadsFreshStateOnlyForTheOwner()
    {
        await Login();
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<JsonElement>(Account)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _maxio.Writes);
        var body = new { productHandle = "standard" };
        var signup = await _client.PostAsJsonAsync(Subscribe, body);
        Assert.AreEqual(HttpStatusCode.Created, signup.StatusCode);
        var result = (await signup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual(42, result.GetProperty("id").GetInt32());
        Assert.AreEqual("active", result.GetProperty("state").GetString());
        Assert.AreEqual("standard", result.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual(12, result.GetProperty("nextBillingDate").GetDateTimeOffset().Day);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.PostAsJsonAsync(Subscribe, body)).StatusCode);
        Assert.AreEqual(2, _maxio.Writes);
        _maxio.State = "past_due";
        var mine = (await _client.GetFromJsonAsync<JsonElement>(Account)).GetProperty("subscriptions");
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        await Login("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<JsonElement>(Account)).GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesConcurrentCreatesAndRefreshesPendingSignup()
    {
        await Login();
        _maxio.LoseRace = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "standard" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(2, _maxio.Writes);
        var result = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("active", result.GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task DoesNotExposeProviderErrorsOrAnotherCustomersSubscription()
    {
        await Login();
        _maxio.WrongOwner = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "standard" });
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Account)).StatusCode);
        _maxio.Unavailable = true;
        var failure = await _client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.IsFalse((await failure.Content.ReadAsStringAsync()).Contains("private-details"));
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        public int Calls, Writes;
        public string State = "active";
        public bool WrongOwner, LoseRace, Unavailable;

        private static object Product(string handle) => new
        {
            product = new
            {
                handle, name = "Standard", price_in_cents = 1250, interval = 1, interval_unit = "month",
                product_family = new { handle = handle == "outside" ? "other-family" : "test-family" },
                require_credit_card = handle == "card-only", archived_at = handle == "archived" ? "2025-01-01T00:00:00Z" : null
            }
        };

        private object Customer => new { id = 17, reference = _customerReference };
        private object Signup => new
        {
            subscription = new
            {
                id = 42, reference = _subscriptionReference, state = State, currency = "EUR",
                customer = WrongOwner ? new { id = 99, reference = "other" } : Customer,
                product = JsonSerializer.SerializeToElement(Product("standard")).GetProperty("product"),
                next_assessment_at = "2028-03-12T15:00:00Z", current_period_ends_at = "2028-03-10T15:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var uri = request.RequestUri!;
            Assert.IsTrue(uri.AbsoluteUri.StartsWith("https://billing.invalid/test-prefix/", StringComparison.Ordinal));
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key:x")), request.Headers.Authorization?.ToString());
            if (Unavailable) return new(HttpStatusCode.TooManyRequests) { Content = new StringContent("private-details") };
            var path = uri.AbsolutePath["/test-prefix/".Length..];
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "site.json": return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                    case "product_families/handle:test-family/products.json":
                        return Json(new[] { "standard", "outside", "archived", "card-only" }.Select(Product));
                    case "customers/lookup.json" when _customerReference != null && uri.Query == "?reference=" + _customerReference:
                        return Json(new { customer = Customer });
                    case "subscriptions/lookup.json" when _subscriptionReference != null && uri.Query == "?reference=" + _subscriptionReference:
                        var result = Json(Signup);
                        State = "active";
                        return result;
                    case "customers/17/subscriptions.json": return Json(new[] { Signup });
                }
                if (path.StartsWith("products/handle/") && !path.Contains("unknown")) return Json(Product(path["products/handle/".Length..^5]));
                return new(HttpStatusCode.NotFound);
            }

            Writes++;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (path == "customers.json")
            {
                var customer = body.GetProperty("customer");
                Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                _customerReference = customer.GetProperty("reference").GetString();
                return LoseRace ? new(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
            }
            Assert.AreEqual("subscriptions.json", path);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(17, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("standard", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            _subscriptionReference = subscription.GetProperty("reference").GetString();
            if (LoseRace) State = "pending";
            return LoseRace ? new(HttpStatusCode.UnprocessableEntity) : Json(Signup);
        }
    }
}
