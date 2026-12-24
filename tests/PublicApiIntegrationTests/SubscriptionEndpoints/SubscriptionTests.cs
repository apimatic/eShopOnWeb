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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _http = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Maxio:ApiKey", "dummy")
            .UseSetting("Maxio:BaseUrl", "https://billing.invalid/test")
            .UseSetting("Maxio:Subdomain", "unused")
            .UseSetting("Maxio:ProductFamilyHandle", "sample")
            .ConfigureServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _billing)));
        _http = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        _http.DefaultRequestHeaders.Authorization = null;
        using var login = await LoginAsync();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _http.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _http.PostAsJsonAsync(Subscribe, new { productHandle = "annual" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _http.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableProductsAndValidatesBeforeWriting()
    {
        var plans = (await _http.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("productHandle").GetString());
        Assert.AreEqual(12000, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "hidden", "card", "other", "unlisted" })
        {
            using var response = await _http.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentUsesJwtIdentityAndAccountReflectsProviderChanges()
    {
        using var login = await LoginAsync();
        var jwt = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        Assert.AreEqual(0, (await ReadMineAsync()).GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerWrites);

        var request = new { productHandle = "annual", email = "untrusted@example.org", customerId = 333, userId = "untrusted" };
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => _http.PostAsJsonAsync(Subscribe, request)));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var result in results)
        {
            var item = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(1234, item.GetProperty("id").GetInt32());
            Assert.AreEqual("annual", item.GetProperty("productHandle").GetString());
            Assert.AreEqual(11000, item.GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("EUR", item.GetProperty("currency").GetString());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual("2030-01-01T00:00:00+00:00", item.GetProperty("nextBillingDate").GetString());
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);

        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await ReadMineAsync())[0].GetProperty("state").GetString());
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await ReadMineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RecoversWritesAfterConflictOrLostResponse()
    {
        _billing.SimulateConflict = true;
        var request = new { productHandle = "annual" };
        using var result = await _http.PostAsJsonAsync(Subscribe, request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        using var retry = await _http.PostAsJsonAsync(Subscribe, request);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow(422, 422)]
    [DataRow(429, 503)]
    [DataRow(500, 503)]
    [DataRow(401, 502)]
    public async Task ProviderErrorsAreSanitized(int status, int expected)
    {
        _billing.Failure = (HttpStatusCode)status;
        using var result = await _http.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(expected, (int)result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    private Task<HttpResponseMessage> LoginAsync() => _http.PostAsJsonAsync("/api/authenticate",
        new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });

    private async Task<JsonElement> ReadMineAsync() =>
        (await _http.GetFromJsonAsync<JsonElement>(Mine + "?customerId=42")).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, CustomerWrites, SubscriptionWrites;
        public string? Email;
        public string State = "active";
        public bool SimulateConflict;
        public HttpStatusCode? Failure;
        private string? _customerReference, _subscriptionReference;
        private object Customer => new { id = 42, reference = _customerReference };
        private static object Product(string handle, bool card = false, string family = "sample", DateTimeOffset? archived = null) =>
            new { name = "Annual", handle, price_in_cents = 12000, interval = 12, interval_unit = "month", require_credit_card = card,
                archived_at = archived, product_family = new { handle = family } };
        private object Subscription => new { subscription = new { id = 1234, reference = _subscriptionReference, product = Product("annual"),
            customer = Customer, product_price_in_cents = 11000, currency = "EUR", state = State, next_assessment_at = "2030-01-01T00:00:00Z" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("dummy:x")), request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            var uri = request.RequestUri;
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/test/product_families/handle:sample/products.json"):
                    Assert.AreEqual("?page=1&per_page=200", uri.Query);
                    return Json(new[] { Product("annual"), Product("hidden", archived: DateTimeOffset.UtcNow),
                        Product("other", family: "different"), Product("card", card: true) }.Select(product => new { product }));
                case ("GET", "/test/customers/lookup.json"):
                    return _customerReference != null && uri.Query == "?reference=" + _customerReference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/test/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    await Task.Delay(20, ct);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Email = customer.GetProperty("email").GetString();
                    _customerReference = customer.GetProperty("reference").GetString();
                    return SimulateConflict ? Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/test/customers/42/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/test/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", sub.GetProperty("product_handle").GetString());
                    if (Failure.HasValue) return Json(new { errors = new[] { "sensitive" } }, Failure.Value);
                    _subscriptionReference = sub.GetProperty("reference").GetString();
                    if (SimulateConflict) throw new HttpRequestException("lost response");
                    return Json(Subscription, HttpStatusCode.Created);
                default: throw new InvalidOperationException("Unexpected billing request");
            }
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
