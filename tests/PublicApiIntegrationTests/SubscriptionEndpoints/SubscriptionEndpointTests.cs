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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _shop = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("UseOnlyInMemoryDatabase", "true");
            builder.UseSetting("Maxio:ApiKey", "test-only");
            builder.UseSetting("Maxio:BaseUrl", "https://billing.invalid/proxy");
            builder.UseSetting("Maxio:ProductFamilyHandle", "membership");
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            });
        });
        _shop = _app.CreateClient(ProgramTest.HttpsOptions);
    }

    [TestCleanup]
    public void Stop()
    {
        _shop.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _shop.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _shop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "annual") =>
        _shop.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<JsonElement> MineAsync() =>
        (await _shop.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithASignInCookie()
    {
        await LoginAsync();
        _shop.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _shop.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _shop.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyPlansCanBePurchasedAndIdentityCannotBeSupplied()
    {
        await LoginAsync();
        var catalog = await _shop.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = catalog.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("annual", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual(12000, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());
        foreach (var handle in new[] { "", "   ", "foreign", "retired", "card", "missing" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        }

        var spoof = await _shop.PostAsJsonAsync("/api/subscriptions", new { productHandle = "annual", customerId = 42 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneSubscriptionAndReadsLiveAccountState()
    {
        await LoginAsync();
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in results)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = json.GetProperty("subscription");
            Assert.AreEqual(101, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(9000, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-01-02T12:00:00Z"), subscription.GetProperty("nextBillingAt").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync()).EnumerateArray().Single().GetProperty("state").GetString());

        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSubscriptionResponseWithoutReposting()
    {
        _billing.CustomerRace = true;
        _billing.LoseSignupResponse = true;
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectedSignupDoesNotLeakProviderDetailsOrDuplicateCustomerOnRetry()
    {
        _billing.RejectSignup = true;
        await LoginAsync();
        var failed = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        _billing.RejectSignup = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task InvalidAccountResponseCannotExposeAnotherCustomerOrCauseAnotherCharge()
    {
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _shop.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        _billing.MalformedListing = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task FailedLookupIsNotTreatedAsMissingCustomer()
    {
        _billing.LookupUnavailable = true;
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string? Email;
        public string State = "active";
        public bool CustomerRace;
        public bool LookupUnavailable;
        public bool RejectSignup;
        public bool LoseSignupResponse;
        public bool WrongOwner;
        public bool MalformedListing;
        private string? _reference;
        private bool _enrolled;
        private object Customer => new { id = 42, reference = _reference };

        private static object Product(string handle, string family = "membership", bool card = false, string? archived = null) =>
            new { handle, name = "Annual", price_in_cents = 12000, interval = 12, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived };

        private object Subscription => new
        {
            subscription = new
            {
                id = 101, customer = WrongOwner ? new { id = 43, reference = "other" } : Customer,
                product = Product("annual"), state = State, currency = "EUR",
                product_price_in_cents = 9000, next_assessment_at = "2030-01-02T12:00:00Z",
                current_period_ends_at = "2030-02-01T12:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")),
                request.Headers.Authorization?.ToString());
            Assert.AreEqual("https://billing.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            switch (request.Method + " " + request.RequestUri.AbsolutePath)
            {
                case "GET /proxy/site.json":
                    return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case "GET /proxy/product_families/handle:membership/products.json":
                    return Json(new[]
                    {
                        new { product = Product("annual") }, new { product = Product("foreign", "other") },
                        new { product = Product("card", card: true) },
                        new { product = Product("retired", archived: "2020-01-01T00:00:00Z") }
                    });
                case "GET /proxy/customers/lookup.json":
                    if (LookupUnavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /proxy/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    await Task.Delay(20, ct);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Email = customer.GetProperty("email").GetString();
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    Assert.IsFalse(_reference.Contains('@'));
                    if (CustomerRace) return Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity);
                    return Json(new { customer = Customer });
                case "GET /proxy/customers/42/subscriptions.json":
                    if (MalformedListing) return Json(new[] { new { subscription = new { id = 101 } } });
                    return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                case "POST /proxy/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(42, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrEmpty(signup.GetProperty("reference").GetString()));
                    if (RejectSignup) return Json(new { errors = new[] { "sensitive" } }, HttpStatusCode.UnprocessableEntity);
                    await Task.Delay(20, ct);
                    _enrolled = true;
                    if (LoseSignupResponse) throw new HttpRequestException("Disconnected");
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing request.");
            }
        }
    }
}
