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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/tenant";
                    options.ApiKey = "test-key";
                    options.Subdomain = "unused";
                    options.ProductFamilyHandle = "books";
                });
                services.AddHttpClient(nameof(ISubscriptionBilling)).ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = ProgramTest.CreateClient(_app);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerTokenEvenWithLoginCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        var login = await _client.PostAsJsonAsync("api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.DEFAULT_PASSWORD
        });
        Assert.IsTrue(login.Headers.Contains("Set-Cookie"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyAvailableFamilyPlansIncludingLaterPages()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual(1250, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
    }

    [TestMethod]
    public async Task RejectsInvalidHandlesAndIdentityOverridesBeforeCreatingCustomers()
    {
        var spoof = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", userId = "another" });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(" ")).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
        foreach (var handle in new[] { "missing", "archived", "card", "foreign" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(handle)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickReturnsOneEnrollmentAndAccountReadsLiveStateOnlyForOwner()
    {
        Assert.AreEqual(0, (await MySubscriptions()).Length);
        Assert.AreEqual(0, _provider.CustomerPosts);
        var results = await Task.WhenAll(Subscribe(), Subscribe());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(27, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("monthly", subscription.GetProperty("plan").GetProperty("productHandle").GetString());
            Assert.AreEqual(1250, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T12:00:00Z"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
            Assert.IsFalse(subscription.TryGetProperty("customer", out _));
        }
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        _provider.State = "past_due";
        Assert.AreEqual("past_due", (await MySubscriptions()).Single().GetProperty("state").GetString());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await MySubscriptions()).Length);
    }

    [TestMethod]
    public async Task ResolvesReferenceRacesAndRejectsMismatchedOwner()
    {
        _provider.ConcurrentCreation = true;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RetryAfterLostResponseDoesNotBillAgain()
    {
        _provider.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        Assert.AreEqual(1, _provider.CustomerPosts);
    }

    [TestMethod]
    public async Task DoesNotTreatUnrelatedValidationErrorAsSuccessOrExposeResponse()
    {
        _provider.Reject = true;
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, (await MySubscriptions()).Length);
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    private async Task<JsonElement[]> MySubscriptions() =>
        (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions").EnumerateArray().ToArray();

    private class BillingHandler : HttpMessageHandler
    {
        public int Requests, CustomerPosts, SubscriptionPosts;
        public bool ConcurrentCreation, WrongOwner, LoseResponse, Reject;
        public string State = "active";
        private string? _customerReference, _subscriptionReference;

        private static object Product(string handle) => new
        {
            handle, name = "Book club", price_in_cents = 1250, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "foreign" ? "music" : "books" },
            archived_at = handle == "archived" ? "2024-01-01T00:00:00Z" : null, require_credit_card = handle == "card"
        };

        private object Customer => new { id = 15, reference = _customerReference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 27, reference = _subscriptionReference, state = State, currency = "CAD",
                next_assessment_at = "2030-04-01T12:00:00Z", product = Product("monthly"),
                customer = WrongOwner ? new { id = 16, reference = "someone-else" } : Customer
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.IsTrue(uri.AbsoluteUri.StartsWith("https://billing.invalid/tenant/"));
            var path = uri.PathAndQuery.Substring("/tenant/".Length);
            if (request.Method == HttpMethod.Get)
            {
                if (path == "site.json") return Json(new { site = new { currency = "CAD" } });
                if (path == "products.json?page=1&per_page=200")
                    return Json(Enumerable.Repeat(new { product = Product("foreign") }, 200));
                if (path == "products.json?page=2&per_page=200")
                    return Json(new[] { "archived", "monthly", "card" }.Select(h => new { product = Product(h) }));
                if (path.StartsWith("products/handle/"))
                {
                    var handle = path["products/handle/".Length..^5];
                    return handle == "missing" ? Missing() : Json(new { product = Product(handle) });
                }
                if (path.StartsWith("customers/lookup.json?reference="))
                    return path == $"customers/lookup.json?reference={_customerReference}" ? Json(new { customer = Customer }) : Missing();
                if (path.StartsWith("subscriptions/lookup.json?reference="))
                    return path == $"subscriptions/lookup.json?reference={_subscriptionReference}" ? Json(Subscription) : Missing();
                if (path == "customers/15/subscriptions.json")
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
            }
            else if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                if (path == "customers.json")
                {
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    return ConcurrentCreation ? Rejection() : Json(new { customer = Customer });
                }
                if (path == "subscriptions.json")
                {
                    Interlocked.Increment(ref SubscriptionPosts);
                    if (Reject) return Rejection();
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(15, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    if (LoseResponse) throw new HttpRequestException();
                    return ConcurrentCreation ? Rejection() : Json(Subscription);
                }
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Rejection() => new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("sensitive") };
        private static HttpResponseMessage Json(object content) => new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };
    }
}
