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
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly Sandbox _sandbox = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ApiKey = "test-only";
                    options.ProductFamilyHandle = "books";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _sandbox);
            }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [TestCleanup]
    public void TearDown() => _factory.Dispose();

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithIdentityCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader" })).StatusCode);
        Assert.AreEqual(0, _sandbox.Calls);
    }

    [TestMethod]
    public async Task OnlyBrowsablePlansCanBePurchasedAndShopperCannotBeOverridden()
    {
        await SignInAsync();
        var response = await _client.GetFromJsonAsync<JsonElement>(Plans);
        var plan = response.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("reader", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1234, plan.GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "  ", "archived", "foreign", "card", "nonexistent" })
        {
            var invalid = await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        var spoof = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader", customerId = 17 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _sandbox.CustomerCreates);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOnceAndAccountReadsLiveOwnerScopedData()
    {
        await SignInAsync();
        var empty = await _client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _sandbox.CustomerCreates);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader" })));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var sub = json.GetProperty("subscription");
            Assert.AreEqual(37, sub.GetProperty("id").GetInt32());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreEqual(1234, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(DateTimeOffset.Parse("2030-01-05T12:00:00Z"), sub.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _sandbox.CustomerCreates);
        Assert.AreEqual(1, _sandbox.SubscriptionCreates);
        _sandbox.State = "past_due";
        var account = await _client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual("past_due", account.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("state").GetString());
        await SignInAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LostResponseOrConcurrentWinnerRecoversByReferenceWithoutReposting(bool loseResponse)
    {
        await SignInAsync();
        _sandbox.LoseResponse = loseResponse;
        _sandbox.ConcurrentWinner = !loseResponse;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _sandbox.CustomerCreates);
        Assert.AreEqual(1, _sandbox.SubscriptionCreates);
    }

    [TestMethod]
    public async Task NeverReturnsASubscriptionBelongingToADifferentCustomer()
    {
        await SignInAsync();
        _sandbox.WrongOwner = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader" });
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
    }

    [TestMethod]
    public async Task FailedLookupDoesNotCreateOrExposeUpstreamErrors()
    {
        await SignInAsync();
        _sandbox.FailLookup = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive detail"));
        Assert.AreEqual(0, _sandbox.CustomerCreates);
    }

    private sealed class Sandbox : HttpMessageHandler
    {
        public int Calls;
        public int CustomerCreates;
        public int SubscriptionCreates;
        public bool LoseResponse;
        public bool ConcurrentWinner;
        public bool WrongOwner;
        public bool FailLookup;
        public string State = "active";
        private string? _customerReference;
        private string? _subscriptionReference;

        private static object Product(string handle, string family = "books", bool card = false, string? archived = null) =>
            new { handle, name = "Reading", price_in_cents = 1234, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived };

        private object Customer => new { id = 17, reference = _customerReference };
        private object Subscription => new { subscription = new { id = 37, reference = _subscriptionReference,
            customer = WrongOwner ? new { id = 18, reference = "another-user" } : Customer, product = Product("reader"),
            state = State, currency = "EUR", next_assessment_at = "2030-01-05T12:00:00Z" } };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")), request.Headers.Authorization?.ToString());
            switch ($"{request.Method} {uri.AbsolutePath}")
            {
                case "GET /prefix/product_families/handle:books/products.json":
                    return Json(new[] { Product("reader"), Product("foreign", "other"), Product("card", card: true),
                        Product("archived", archived: "2020-01-01T00:00:00Z") }.Select(product => new { product }));
                case "GET /prefix/customers/lookup.json":
                    if (FailLookup) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("sensitive detail") };
                    return uri.Query == $"?reference={_customerReference}" ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerCreates);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    if (ConcurrentWinner) return new(HttpStatusCode.UnprocessableEntity);
                    return Json(new { customer = Customer });
                case "GET /prefix/subscriptions/lookup.json":
                    return uri.Query == $"?reference={_subscriptionReference}" ? Json(Subscription) : new(HttpStatusCode.NotFound);
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionCreates);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("subscription");
                    Assert.AreEqual(17, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("reader", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = sub.GetProperty("reference").GetString();
                    if (LoseResponse) throw new HttpRequestException();
                    if (ConcurrentWinner) return new(HttpStatusCode.UnprocessableEntity);
                    return Json(Subscription);
                case "GET /prefix/customers/17/subscriptions.json":
                    return Json(new[] { Subscription });
                default:
                    throw new AssertFailedException("Unexpected billing request");
            }
        }
    }
}
