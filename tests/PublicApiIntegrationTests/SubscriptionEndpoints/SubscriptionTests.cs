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
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(settings =>
                {
                    settings.ApiKey = _billing.Key;
                    settings.ProductFamilyHandle = "membership";
                    settings.BaseUrl = "https://billing.invalid/prefix";
                    settings.Subdomain = null;
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task<HttpClient> LoginAsync(string user = "demouser@microsoft.com")
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var login = await client.PostAsJsonAsync("api/authenticate", new
        {
            username = user, password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var json = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.GetProperty("token").GetString());
        return client;
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenAfterCookieLogin()
    {
        using var client = await LoginAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "gold" })).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task ListsAvailableFamilyPlansAndRejectsInvalidInputBeforeWrites()
    {
        using var client = await LoginAsync();
        var catalog = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = catalog.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("gold", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual(1234, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());

        foreach (var body in new object[] { new { }, new { productHandle = " " }, new { productHandle = "gold", userId = "someone" } })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", body)).StatusCode);
        foreach (var handle in new[] { "retired", "outside", "card", "bogus" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle })).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentPostsConvergeAndAccountReadsLiveStateForOnlyTheCaller()
    {
        using var client = await LoginAsync();
        var before = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, before.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerWrites);

        var pair = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => client.PostAsJsonAsync("api/subscriptions", new { productHandle = "gold" })));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, pair.Select(r => r.StatusCode).ToArray());
        foreach (var response in pair)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = json.GetProperty("subscription");
            Assert.AreEqual(84, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(1100, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(6, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Month);
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _billing.State = "past_due";
        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("past_due", mine.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        using var other = await LoginAsync("admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task RecoversWhenAnotherServerWinsBothWrites()
    {
        using var client = await LoginAsync();
        _billing.ConcurrentWinner = true;
        var result = await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "gold" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RetryAfterLostResponseReadsCommittedEnrollment()
    {
        using var client = await LoginAsync();
        _billing.LoseResponse = true;
        var request = new { productHandle = "gold" };
        var first = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.IsFalse((await first.Content.ReadAsStringAsync()).Contains(_billing.Key));
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ThrottlingStopsFurtherRequestsAndHidesProviderDetails()
    {
        using var client = await LoginAsync();
        _billing.Throttle = true;
        for (var i = 0; i < 2; i++)
        {
            var response = await client.GetAsync("api/my-subscriptions");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(_billing.Key));
        }
        Assert.AreEqual(1, _billing.Calls);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public string Key { get; } = Guid.NewGuid().ToString();
        public int Calls, CustomerWrites, SubscriptionWrites;
        public string State = "active";
        public bool ConcurrentWinner, LoseResponse, Throttle;
        private string? _customerReference;

        private static object Product(string handle = "gold", string family = "membership", bool archived = false, bool card = false) =>
            new { handle, name = "Gold", price_in_cents = 1234, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived ? "2024-01-01T00:00:00Z" : null, require_credit_card = card };

        private object Customer => new { id = 42, reference = _customerReference };
        private object Subscription => new { subscription = new { id = 84, customer = Customer, product = Product(), state = State,
            product_price_in_cents = 1100, currency = "EUR", next_assessment_at = "2028-06-15T13:45:00+02:00" } };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")), request.Headers.Authorization?.ToString());
            if (Throttle) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(Key) };
            switch (request.Method.Method + " " + request.RequestUri.AbsolutePath)
            {
                case "GET /prefix/site.json":
                    return Json(new { site = new { currency = "EUR" } });
                case "GET /prefix/product_families/handle:membership/products.json":
                    return Json(new[] { Product(), Product("outside", "other"), Product("retired", archived: true), Product("card", card: true) }
                        .Select(product => new { product }));
                case "GET /prefix/customers/lookup.json":
                    return request.RequestUri.Query == "?reference=" + _customerReference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var create = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var customer = create.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    Assert.IsTrue(Guid.TryParse(create.GetProperty("uniqueness_token").GetString(), out _));
                    _customerReference = customer.GetProperty("reference").GetString();
                    return ConcurrentWinner ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case "GET /prefix/customers/42/subscriptions.json":
                    return Json(SubscriptionWrites == 0 ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    await Task.Delay(30, cancellationToken);
                    Interlocked.Increment(ref SubscriptionWrites);
                    var enroll = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    Assert.IsTrue(Guid.TryParse(enroll.GetProperty("uniqueness_token").GetString(), out _));
                    var subscription = enroll.GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("gold", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    if (LoseResponse) throw new HttpRequestException(Key);
                    return ConcurrentWinner ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription);
                default:
                    throw new InvalidOperationException("Unexpected billing request.");
            }
        }
    }
}
