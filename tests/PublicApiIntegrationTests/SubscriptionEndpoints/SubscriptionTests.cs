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
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(o =>
            {
                o.ApiKey = "fake-key";
                o.BaseUrl = "https://billing.invalid/prefix";
                o.Subdomain = null;
                o.ProductFamilyHandle = "test-family";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        using var result = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "standard") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, userId = "other", email = "other@example.org", customerId = 123 });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyAvailableFamilyPlansAndValidatesBeforeCreatingCustomer()
    {
        await LoginAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("standard", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(2345, plans[0].GetProperty("priceInCents").GetInt64());
        foreach (var handle in new[] { " ", "unknown", "archived", "other-family", "needs-card" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndReadsLiveAccountState()
    {
        await LoginAsync();
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var sub = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(71, sub.GetProperty("id").GetInt64());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreEqual("EUR", sub.GetProperty("currency").GetString());
            Assert.AreEqual(2345, sub.GetProperty("plan").GetProperty("priceInCents").GetInt64());
            Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), sub.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
        _billing.State = "past_due";
        var mine = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("past_due", mine.GetProperty("subscriptions")[0].GetProperty("state").GetString());

        await LoginAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions?customerId=81");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerPosts);
    }

    [TestMethod]
    public async Task ReconcilesLostWriteResponseWithoutPostingTwice()
    {
        await LoginAsync();
        _billing.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoesNotExposeProviderErrorsOrTreatAuthFailureAsMissingCustomer()
    {
        await LoginAsync();
        _billing.FailLookup = true;
        using var error = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.IsFalse((await error.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, _billing.CustomerPosts);
        _billing.FailLookup = false;
        _billing.RejectSubscription = true;
        using var rejected = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private"));
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, CustomerPosts, SubscriptionPosts;
        public bool LoseResponse, FailLookup, RejectSubscription;
        public string State = "active";
        private string? _customerReference, _subscriptionReference;
        private object Customer => new { id = 81, reference = _customerReference };
        private static object Product => new { handle = "standard", name = "Standard", price_in_cents = 2345, interval = 1, interval_unit = "month" };
        private object Subscription => new
        {
            subscription = new { id = 71, customer = Customer, product = Product, reference = _subscriptionReference,
                currency = "EUR", state = State, next_assessment_at = "2030-02-01T00:00:00Z", current_period_ends_at = "2030-03-01T00:00:00Z" }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key:x")), request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            switch (request.Method.Method + " " + request.RequestUri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:test-family/products.json":
                    return Json(new object[]
                    {
                        new { product = Product },
                        new { product = new { handle = "needs-card", require_credit_card = true } },
                        new { product = new { handle = "other-family", product_family = new { handle = "other" } } },
                        new { product = new { handle = "archived", archived_at = "2023-01-01T00:00:00Z" } }
                    });
                case "GET /prefix/customers/lookup.json":
                    if (FailLookup) return Json("private", HttpStatusCode.Unauthorized);
                    return _customerReference != null && request.RequestUri.Query == "?reference=" + _customerReference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    Assert.AreNotEqual("eshop-other", _customerReference);
                    return Json(new { customer = Customer });
                case "GET /prefix/customers/81/subscriptions.json":
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionPosts);
                    await Task.Delay(40, ct); // Expose a check-then-create race if the account lock is removed.
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(81, sub.GetProperty("customer_id").GetInt64());
                    Assert.AreEqual("standard", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    if (RejectSubscription) return Json(new { errors = new[] { "private" } }, HttpStatusCode.UnprocessableEntity);
                    _subscriptionReference = sub.GetProperty("reference").GetString();
                    if (LoseResponse) throw new HttpRequestException("Response lost");
                    return Json(Subscription, HttpStatusCode.Created);
                default: throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
