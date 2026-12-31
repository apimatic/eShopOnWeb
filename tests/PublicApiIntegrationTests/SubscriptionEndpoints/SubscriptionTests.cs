using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "fixture-key";
                    options.Subdomain = null;
                    options.ProductFamilyHandle = "books";
                    options.BaseUrl = "https://billing.invalid/prefix";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "reader") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    [TestMethod]
    public async Task RequiresBearerEvenWithSignInCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersEligiblePlansAndValidatesBeforeCreatingCustomer()
    {
        await SignInAsync();
        var catalog = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = catalog.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("reader", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1200, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "reader", customerId = 41 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        foreach (var handle in new[] { "missing", "archived", "outside", "card" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerPosts);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentIsIdempotentAndUsesLiveOwnerScopedData()
    {
        await SignInAsync();
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = result.GetProperty("subscription");
            Assert.AreEqual(87, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(1000, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-01-05T00:00:00Z"),
                subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        }

        _provider.State = "past_due";
        var mine = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("past_due", mine.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        await SignInAsync("admin@microsoft.com");
        var theirs = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LostResponseIsSafeToRetry()
    {
        await SignInAsync();
        _provider.LoseResponse = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider detail"));
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesReferenceConflictsFromAnotherInstance()
    {
        await SignInAsync();
        _provider.ConflictingWrites = true;
        var result = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(87, body.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task GenuineRejectionDoesNotReportAnEnrollment()
    {
        await SignInAsync();
        _provider.RejectSubscription = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider detail"));
        var mine = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnerInProviderData()
    {
        await SignInAsync();
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        public int Calls;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool WrongOwner;
        public bool LoseResponse;
        public bool ConflictingWrites;
        public bool RejectSubscription;
        public string State = "active";

        private static object Product(string handle, string family = "books", bool card = false, string? archived = null) =>
            new { name = "Reading", handle, price_in_cents = 1200, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived, require_credit_card = card };

        private object Customer => new { id = 41, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 87, state = State, product = Product("reader"), product_price_in_cents = 1000, currency = "EUR",
                customer = WrongOwner ? new { id = 7, reference = "unrelated" } : Customer,
                next_assessment_at = "2030-01-05T00:00:00Z", current_period_ends_at = "2030-02-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var url = request.RequestUri!;
            Assert.AreEqual("billing.invalid", url.Host);
            Assert.AreEqual("Basic Zml4dHVyZS1rZXk6eA==", request.Headers.Authorization?.ToString());
            switch ((request.Method.Method, url.AbsolutePath))
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/prefix/product_families/handle:books/products.json"):
                    return Json(new[]
                    {
                        new { product = Product("reader") }, new { product = Product("card", card: true) },
                        new { product = Product("outside", "other") },
                        new { product = Product("archived", archived: "2024-02-01T00:00:00Z") }
                    });
                case ("GET", "/prefix/customers/lookup.json"):
                    return _reference != null && url.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    return ConflictingWrites ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/41/subscriptions.json"):
                    return Json(SubscriptionPosts == 0 || RejectSubscription ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/prefix/subscriptions.json"):
                    var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(41, body.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("reader", body.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("reference").GetString()));
                    await Task.Delay(30, ct);
                    Interlocked.Increment(ref SubscriptionPosts);
                    if (LoseResponse) throw new HttpRequestException("private provider detail");
                    if (ConflictingWrites || RejectSubscription)
                        return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        {
                            Content = JsonContent.Create(new { errors = new[] { "private provider detail" } })
                        };
                    return Json(Subscription);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
