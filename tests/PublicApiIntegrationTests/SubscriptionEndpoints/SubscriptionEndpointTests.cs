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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _api = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-only";
                options.Subdomain = null;
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ProductFamilyHandle = "sample-family";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
        }));
        _api = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _api.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _api.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(token));
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "annual") =>
        _api.PostAsJsonAsync("api/subscriptions", new { productHandle, customerId = 123, email = "other@example.org" });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await LoginAsync();
        _api.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyProductsCanBePurchased()
    {
        await LoginAsync();
        var catalog = await _api.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = catalog.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("annual", plan.GetProperty("handle").GetString());
        Assert.AreEqual(6000, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        foreach (var handle in new[] { "other-family", "archived", "card-only", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentAndLaterSignupsReturnOneEnrollmentAndOnlyToItsOwner()
    {
        await LoginAsync();
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var item = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(82, item.GetProperty("id").GetInt32());
            Assert.AreEqual(5500, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(2030, item.GetProperty("nextBillingAt").GetDateTimeOffset().Year);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        _provider.State = "past_due";
        var mine = await _api.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("past_due", mine.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        var theirs = await _api.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerPosts);
    }

    [TestMethod]
    public async Task ReconcilesCustomerConflictAndLostSignupResponseWithoutReposting()
    {
        await LoginAsync();
        _provider.LoseResponses = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 502)]
    public async Task SanitizesErrorsAndPausesOnThrottle(int upstream, int expected)
    {
        await LoginAsync();
        _provider.Failure = (HttpStatusCode)upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private-provider-data"));
        if (upstream == 429)
        {
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
            Assert.AreEqual(1, _provider.Calls);
        }
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerPosts, SubscriptionPosts;
        public bool LoseResponses;
        public HttpStatusCode? Failure;
        public string State = "active";
        private string? _reference;
        private string? _customerToken;

        private object Customer => new { id = 41, reference = _reference };
        private static object Product(string handle, string family = "sample-family", bool archived = false, bool card = false) => new
        {
            product = new { handle, name = "Annual", price_in_cents = 6000, interval = 12, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived ? "2025-01-01T00:00:00Z" : null, require_credit_card = card }
        };
        private object Enrollment => new
        {
            subscription = new { id = 82, customer = Customer, product = JsonSerializer.SerializeToElement(Product("annual")).GetProperty("product"),
                state = State, currency = "CAD", product_price_in_cents = 5500, next_assessment_at = "2030-02-01T12:00:00Z" }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("test-only:X", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            if (Failure.HasValue) return new(Failure.Value) { Content = new StringContent("private-provider-data") };
            switch (request.RequestUri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Json(new { site = new { currency = "CAD", test = true, relationship_invoicing_enabled = true } });
                case "/prefix/product_families/handle:sample-family/products.json":
                    return Json(new[] { Product("annual"), Product("other-family", "unrelated"), Product("archived", archived: true), Product("card-only", card: true) });
                case "/prefix/customers/lookup.json":
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case "/prefix/customers/41/subscriptions.json":
                    return Json(SubscriptionPosts == 0 ? Array.Empty<object>() : new[] { Enrollment });
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var token = payload.GetProperty("uniqueness_token").GetString();
            Assert.IsTrue(Guid.TryParse(token, out _));
            if (request.RequestUri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var customer = payload.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                _customerToken = token;
                return LoseResponses ? new(HttpStatusCode.Conflict) : Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", request.RequestUri.AbsolutePath);
            Interlocked.Increment(ref SubscriptionPosts);
            Assert.AreNotEqual(_customerToken, token);
            var signup = payload.GetProperty("subscription");
            Assert.AreEqual(_reference, signup.GetProperty("customer_reference").GetString());
            Assert.AreEqual("annual", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            if (LoseResponses) throw new HttpRequestException();
            return Json(Enrollment);
        }
    }
}
