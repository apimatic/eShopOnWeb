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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void CreateApp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(o =>
                {
                    o.BaseUrl = "https://example.invalid/proxy";
                    o.Subdomain = null;
                    o.ApiKey = "fixture";
                    o.ProductFamilyHandle = "memberships";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
    }

    [TestCleanup]
    public void DisposeApp() => _app.Dispose();

    private async Task<HttpClient> LoginAsync(string username = "demouser@microsoft.com")
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        var login = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        using var client = await LoginAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" })).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task ListsOnlyEligibleFamilyPlansAndRejectsForgedInputBeforeWrites()
    {
        using var client = await LoginAsync();
        var result = await client.GetFromJsonAsync<JsonElement>(Plans);
        var plan = result.GetProperty("plans").EnumerateArray().Single().Deserialize<SubscriptionPlan>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.AreEqual(new SubscriptionPlan("annual", "Annual", 5400, "CAD", 12, "month"), plan);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual", customerId = 19 })).StatusCode);
        foreach (var productHandle in new[] { "archived", "foreign", "card", "missing" })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Subscribe, new { productHandle })).StatusCode);
        }
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOnceAndAccountReadsLiveValuesForOnlyTheCaller()
    {
        using var client = await LoginAsync();
        var empty = await client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _provider.CustomerWrites);

        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" })));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            var item = body.GetProperty("subscription");
            Assert.AreEqual(101, item.GetProperty("id").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(4800, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(BillingHandler.Next, item.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);

        _provider.State = "on_hold";
        var mine = await client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual("on_hold", mine.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("state").GetString());
        using var other = await LoginAsync("admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesCustomerAndSubscriptionConflictsAgainstProvider()
    {
        using var client = await LoginAsync();
        _provider.Race = true;
        var result = await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostCreateResponseCanBeRetriedWithoutDuplicate()
    {
        using var client = await LoginAsync();
        _provider.LoseResponse = true;
        var body = new { productHandle = "annual" };
        var failed = await client.PostAsJsonAsync(Subscribe, body);
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("sensitive"));
        var replay = await client.PostAsJsonAsync(Subscribe, body);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync(Mine)).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public static readonly DateTimeOffset Next = new(2031, 6, 2, 12, 0, 0, TimeSpan.Zero);
        public int Calls;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool Race;
        public bool LoseResponse;
        public bool WrongOwner;
        public string State = "active";
        private string? _customerReference;
        private string? _subscriptionReference;
        private object Customer => new { id = 73, reference = _customerReference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 101, state = State, reference = _subscriptionReference, currency = "CAD",
                product_price_in_cents = 4800, next_assessment_at = Next, product = Product("annual"),
                customer = WrongOwner ? new { id = 99, reference = "wrong" } : Customer
            }
        };

        private static object Product(string handle, string family = "memberships", bool card = false, bool archived = false) =>
            new
            {
                handle, name = "Annual", price_in_cents = 5400, interval = 12, interval_unit = "month",
                require_credit_card = card, archived_at = archived ? Next : (DateTimeOffset?)null,
                product_family = new { handle = family }
            };

        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("https://example.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:x")), request.Headers.Authorization!.ToString());
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("GET", "/proxy/site.json"):
                    return Ok(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/proxy/product_families/handle:memberships/products.json"):
                    return Ok(new[]
                    {
                        new { product = Product("annual") }, new { product = Product("foreign", "other") },
                        new { product = Product("card", card: true) }, new { product = Product("archived", archived: true) }
                    });
                case ("GET", "/proxy/customers/lookup.json"):
                    return _customerReference != null && request.RequestUri.Query == $"?reference={_customerReference}"
                        ? Ok(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/proxy/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    await Task.Delay(20, cancellationToken);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_customerReference));
                    return Race ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Ok(new { customer = Customer });
                case ("GET", "/proxy/customers/73/subscriptions.json"):
                    return Ok(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/proxy/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    var content = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var subscription = content.GetProperty("subscription");
                    Assert.AreEqual(73, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_subscriptionReference));
                    if (LoseResponse)
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("sensitive") };
                    }
                    return Race ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Ok(Subscription);
                default:
                    throw new AssertFailedException("Unexpected billing request.");
            }
        }
    }
}
