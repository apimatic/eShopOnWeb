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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fake-key";
                options.ProductFamilyHandle = "sample-family";
                options.Subdomain = null;
                options.BaseUrl = "https://billing.invalid/prefix";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _client = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    [TestMethod]
    public async Task OnlyBearerTokensCanAccessBilling()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task CatalogIsScopedAndRejectsInvalidHandlesBeforeCreatingCustomers()
    {
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual("EUR", plans[0].GetProperty("currency").GetString());
        Assert.AreEqual(1250, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await EnrollAsync(" ")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await EnrollAsync("retired")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await EnrollAsync("other")).StatusCode);
        Assert.AreEqual(0, (await ListAsync()).GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task ConcurrentPostsUseJwtAccountAndReturnOneLiveSubscription()
    {
        var login = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var results = await Task.WhenAll(EnrollAsync(), EnrollAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var item = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(19, item.GetProperty("id").GetInt32());
            Assert.AreEqual(900, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(2030, item.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
            Assert.IsFalse(item.TryGetProperty("customer", out _));
        }
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        _maxio.State = "past_due";
        var mine = await ListAsync();
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await ListAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RejectsProviderResponseForAnotherCustomer()
    {
        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync()).StatusCode);
        _maxio.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesUniquenessConflictsAgainstMaxio()
    {
        _maxio.ConflictOnCreate = true;
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, (await ListAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RetryAfterLostResponseReadsExistingEnrollmentAndDoesNotExposeProviderBody()
    {
        _maxio.LoseResponse = true;
        var failed = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private provider details"));
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    private Task<HttpResponseMessage> EnrollAsync(string handle = "monthly") => _client.PostAsJsonAsync(Subscribe,
        new { productHandle = handle, customerId = 500, email = "someone@example.org", userId = "someone" });

    private async Task<JsonElement> ListAsync() => (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public int Calls;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool ConflictOnCreate;
        public bool LoseResponse;
        public bool WrongOwner;
        public string State = "active";
        private string? _customerReference;
        private string? _subscriptionReference;

        private static object Product(string handle, string family = "sample-family", string? archived = null) => new
        {
            handle, name = "Monthly", price_in_cents = 1250, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };
        private object Customer => new { id = 32, reference = _customerReference };
        private object Subscription => new
        {
            id = 19, reference = _subscriptionReference, product = Product("monthly"),
            customer = WrongOwner ? new { id = 500, reference = "another-user" } : Customer,
            state = State, currency = "EUR", product_price_in_cents = 900, next_assessment_at = "2030-02-01T12:00:00Z"
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key:x")), request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            switch ((request.Method.Method, request.RequestUri.AbsolutePath))
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/prefix/product_families/handle:sample-family/products.json"):
                    return Json(new[] { new { product = Product("monthly") }, new { product = Product("other", "another-family") },
                        new { product = Product("retired", archived: "2024-02-01T00:00:00Z") } });
                case ("GET", "/prefix/customers/lookup.json"):
                    return _customerReference != null && request.RequestUri.Query == $"?reference={_customerReference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrEmpty(_customerReference));
                    return ConflictOnCreate ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/32/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { new { subscription = Subscription } });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var data = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("subscription");
                    Assert.AreEqual(32, data.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", data.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", data.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = data.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrEmpty(_subscriptionReference));
                    if (LoseResponse) return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("private provider details") };
                    return ConflictOnCreate ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { subscription = Subscription });
                default:
                    throw new InvalidOperationException("Unexpected Maxio request");
            }
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
