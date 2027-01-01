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
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(settings =>
                {
                    settings.BaseUrl = "https://billing.invalid/prefix";
                    settings.ApiKey = _billing.Key;
                    settings.ProductFamilyHandle = "sample-family";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = ProgramTest.CreateHttpsClient(_app);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task AuthenticateAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "annual") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, customerId = 99, userId = "someone-else" });

    private async Task<JsonElement> MineAsync()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        return result.GetProperty("subscriptions");
    }

    [TestMethod]
    public async Task RequiresBearerEvenWhenAuthenticationCookieIsPresent()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyAvailablePlansAndValidatesBeforeCreatingCustomer()
    {
        await AuthenticateAsync();
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plans = result.GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1200, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync("retired")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync("other")).StatusCode);
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(0, _billing.Customers);
    }

    [TestMethod]
    public async Task ConcurrentPostsReturnOneEnrollmentAndReadLiveAccountState()
    {
        await AuthenticateAsync();
        var replies = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            replies.Select(r => r.StatusCode).ToArray());
        foreach (var reply in replies)
        {
            var json = await reply.Content.ReadFromJsonAsync<JsonElement>();
            var item = json.GetProperty("subscription");
            Assert.AreEqual(42, item.GetProperty("id").GetInt32());
            Assert.AreEqual(900, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(2030, item.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        }

        _billing.State = "past_due";
        var subscriptions = await MineAsync();
        Assert.AreEqual(1, subscriptions.GetArrayLength());
        Assert.AreEqual("past_due", subscriptions[0].GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);
        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesDuplicateWritesWithRemoteRecords()
    {
        await AuthenticateAsync();
        _billing.SimulateConflict = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task DoesNotAssumeConflictMeansEnrollmentSucceeded()
    {
        await AuthenticateAsync();
        _billing.UnresolvedConflict = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnerReturnedByBilling()
    {
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        var result = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("annual"));
    }

    [TestMethod]
    public async Task ProviderErrorsDoNotExposeResponseOrCreateOnFailedLookup()
    {
        await AuthenticateAsync();
        _billing.FailLookup = true;
        var result = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains(_billing.Key));
        Assert.AreEqual(0, _billing.Customers);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public string Key { get; } = Guid.NewGuid().ToString();
        public int Requests;
        public int Customers;
        public int Subscriptions;
        public bool FailLookup;
        public bool SimulateConflict;
        public bool UnresolvedConflict;
        public bool WrongOwner;
        public string State = "active";
        private string? _reference;
        private string? _customerToken;
        private object Customer => new { id = 7, reference = _reference };
        private static object Product => new
        {
            handle = "annual", name = "Annual", price_in_cents = 1200, interval = 12, interval_unit = "month",
            product_family = new { handle = "sample-family" }
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 42, state = State, product = Product, customer = WrongOwner ? new { id = 99 } : Customer,
                currency = "EUR",
                product_price_in_cents = 900, next_assessment_at = "2030-01-01T12:30:00Z"
            }
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")),
                request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Json(new { site = new { relationship_invoicing_enabled = true, currency = "EUR" } });
                case "/prefix/product_families/handle:sample-family/products.json":
                    return Json(new object[]
                    {
                        new { product = Product },
                        new { product = new { handle = "retired", archived_at = "2022-01-01T00:00:00Z" } },
                        new { product = new { handle = "other", product_family = new { handle = "elsewhere" } } }
                    });
                case "/prefix/customers/lookup.json":
                    if (FailLookup) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(Key) };
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/customers/7/subscriptions.json":
                    return Json(Subscriptions == 0 || UnresolvedConflict ? Array.Empty<object>() : new[] { Subscription });
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            var token = body.GetProperty("uniqueness_token").GetString();
            Assert.IsFalse(string.IsNullOrEmpty(token));
            if (request.RequestUri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref Customers);
                await Task.Delay(20, ct);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                _customerToken = token;
                return SimulateConflict ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
            }

            Assert.AreEqual("/prefix/subscriptions.json", request.RequestUri.AbsolutePath);
            Assert.AreNotEqual(_customerToken, token);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(7, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("annual", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref Subscriptions);
            return SimulateConflict || UnresolvedConflict ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription);
        }
    }
}
