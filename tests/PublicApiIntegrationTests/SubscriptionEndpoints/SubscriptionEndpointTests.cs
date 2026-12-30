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
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.Subdomain = null;
                    options.ApiKey = _billing.Key;
                    options.ProductFamilyHandle = "hosting";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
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
        var auth = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        auth.EnsureSuccessStatusCode();
        var result = await auth.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", result.GetProperty("token").GetString());
    }

    [TestMethod]
    public async Task EvenAnIdentityCookieDoesNotAuthorizeBilling()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, new { })).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyPlansCanBePurchased()
    {
        await LoginAsync();
        _billing.FullFirstPage = true;
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1250, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plans[0].GetProperty("currency").GetString());

        foreach (var productHandle in new[] { null, " ", "archived", "external", "card", "unknown" })
        {
            var result = await _client.PostAsJsonAsync(Subscribe, new { productHandle });
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        }
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentSignupsAndReplayShareOneEnrollmentAndRespectTheToken()
    {
        await LoginAsync();
        var empty = await _client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerPosts);

        var request = new { productHandle = "monthly", email = "other@example.org", customerId = 99, userId = "other" };
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _client.PostAsJsonAsync(Subscribe, request)));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(27, body.GetProperty("subscription").GetProperty("id").GetInt32());
        }

        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);

        var account = await _client.GetFromJsonAsync<JsonElement>(Mine);
        var sub = account.GetProperty("subscriptions")[0];
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.AreEqual(950, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(BillingHandler.Next, sub.GetProperty("nextBillingAt").GetDateTimeOffset());

        await LoginAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerPosts);
    }

    [TestMethod]
    public async Task ReconcilesConcurrentRemoteWrites()
    {
        await LoginAsync();
        _billing.SimulateConflicts = true;
        var result = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RetryAfterLostCreateResponseRecoversTheOriginalEnrollment()
    {
        await LoginAsync();
        _billing.LoseCreateResponse = true;
        var request = new { productHandle = "monthly" };
        var first = await _client.PostAsJsonAsync(Subscribe, request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var retry = await _client.PostAsJsonAsync(Subscribe, request);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FailedLookupNeverCreatesACustomerOrDisclosesProviderDetails()
    {
        await LoginAsync();
        _billing.LookupError = HttpStatusCode.Unauthorized;
        var result = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains(_billing.Key));
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task OwnerMismatchFailsClosed()
    {
        await LoginAsync();
        var signup = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "monthly" });
        signup.EnsureSuccessStatusCode();
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public static readonly DateTimeOffset Next = new(2028, 1, 9, 12, 30, 0, TimeSpan.FromHours(2));
        public readonly string Key = Guid.NewGuid().ToString();
        public int Requests;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string? Email;
        public bool WrongOwner;
        public bool SimulateConflicts;
        public bool LoseCreateResponse;
        public bool FullFirstPage;
        public HttpStatusCode? LookupError;
        private string? _reference;

        private object Customer => new { id = 11, reference = _reference };
        private static object Product(string handle) => new
        {
            handle, name = "Hosting", price_in_cents = 1250, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "external" ? "other" : "hosting" },
            archived_at = handle == "archived" ? "2024-01-01T00:00:00Z" : null,
            require_credit_card = handle == "card"
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 27, state = "active", currency = "EUR", next_assessment_at = Next,
                product_price_in_cents = 950, product = Product("monthly"),
                customer = WrongOwner ? new { id = 21, reference = "another" } : Customer
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":x")),
                request.Headers.Authorization?.ToString());
            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:hosting/products.json":
                    if (FullFirstPage && uri.Query == "?page=1&per_page=200")
                        return Json(Enumerable.Repeat(new { product = Product("archived") }, 200));
                    Assert.AreEqual(FullFirstPage ? "?page=2&per_page=200" : "?page=1&per_page=200", uri.Query);
                    return Json(new[] { "monthly", "archived", "external", "card" }
                        .Select(handle => new { product = Product(handle) }));
                case "GET /prefix/site.json":
                    return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case "GET /prefix/customers/lookup.json":
                    if (LookupError.HasValue) return Json(new { errors = Key }, LookupError.Value);
                    if (_reference == null || uri.Query != "?reference=" + _reference)
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return Json(new { customer = Customer });
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerPosts);
                    await Task.Delay(20, token);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("customer");
                    _reference = customer.GetProperty("reference").GetString();
                    Email = customer.GetProperty("email").GetString();
                    return SimulateConflicts ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer }, HttpStatusCode.Created);
                case "GET /prefix/customers/11/subscriptions.json":
                    return Json(SubscriptionPosts == 0 ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("subscription");
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual(11, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(sub.GetProperty("reference").GetString()));
                    Interlocked.Increment(ref SubscriptionPosts);
                    if (LoseCreateResponse) throw new HttpRequestException();
                    return SimulateConflicts ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing call.");
            }
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
