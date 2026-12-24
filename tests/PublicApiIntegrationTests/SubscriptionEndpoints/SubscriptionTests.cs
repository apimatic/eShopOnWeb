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
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(o =>
                {
                    o.BaseUrl = "http://billing.invalid/prefix";
                    o.ApiKey = "test-only";
                    o.ProductFamilyHandle = "sample";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "starter") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle });

    private async Task<JsonElement> MineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithLoginCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task ListsOnlyEligiblePlansAndRejectsInvalidRequestsBeforeWrites()
    {
        await LoginAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("starter", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(9100, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoofed = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "starter", customerId = 15 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoofed.StatusCode);
        foreach (var handle in new[] { "unknown", "archived", "foreign", "card" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentUsesOneCustomerAndSubscriptionAndReadsLiveAccountState()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var result = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(73, result.GetProperty("id").GetInt32());
            Assert.AreEqual(8900, result.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", result.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2031-09-01T06:00:00Z"), result.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _billing.State = "past_due";
        var mine = await MineAsync();
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledOnRetryWithoutASecondPost()
    {
        await LoginAsync();
        _billing.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectionDoesNotLeakUpstreamDetailsAndRetryReusesCustomer()
    {
        await LoginAsync();
        _billing.Reject = true;
        var rejection = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejection.StatusCode);
        Assert.IsFalse((await rejection.Content.ReadAsStringAsync()).Contains("sensitive"));
        _billing.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task LookupFailureIsNotTreatedAsAMissingCustomer()
    {
        await LoginAsync();
        _billing.LookupFailure = HttpStatusCode.TooManyRequests;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        _billing.LookupFailure = HttpStatusCode.Unauthorized;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task CustomerConflictIsReconciledAndMismatchedOwnershipFailsClosed()
    {
        await LoginAsync();
        _billing.CustomerConflict = true;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    // A stateful stand-in at the HTTP boundary, never a live Maxio site.
    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool LoseResponse, Reject, CustomerConflict, WrongOwner;
        public HttpStatusCode? LookupFailure;
        public string State = "active";
        private string? _reference;
        private bool _subscribed;
        private object Customer => new { id = 27, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 73, customer = WrongOwner ? new { id = 99, reference = "other" } : Customer,
                product = Product("starter"), state = State,
                currency = "EUR", product_price_in_cents = 8900, next_assessment_at = "2031-09-01T06:00:00Z"
            }
        };

        private static object Product(string handle) => new
        {
            handle, name = "Starter", interval = 1, interval_unit = "month", price_in_cents = 9100,
            product_family = new { handle = handle == "foreign" ? "other" : "sample" },
            require_credit_card = handle == "card", archived_at = handle == "archived" ? "2020-01-01T00:00:00Z" : null
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")), request.Headers.Authorization?.ToString());
            Assert.AreEqual("http://billing.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/prefix/product_families/handle:sample/products.json":
                        return Json(new[] { "starter", "archived", "card", "foreign" }.Select(h => new { product = Product(h) }));
                    case "/prefix/customers/lookup.json":
                        if (LookupFailure != null) return new HttpResponseMessage(LookupFailure.Value);
                        return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/27/subscriptions.json":
                        return Json(_subscribed ? new[] { Subscription } : Array.Empty<object>());
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                if (CustomerConflict)
                    return Json(new { errors = new { customer = "duplicate reference" } }, HttpStatusCode.UnprocessableEntity);
                return Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionWrites);
            var signup = body.GetProperty("subscription");
            Assert.AreEqual(27, signup.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("starter", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            if (Reject) return Json(new { errors = new[] { "sensitive" } }, HttpStatusCode.UnprocessableEntity);
            await Task.Delay(30, ct);
            _subscribed = true;
            if (LoseResponse) throw new HttpRequestException("connection lost");
            return Json(Subscription, HttpStatusCode.Created);
        }
    }
}
