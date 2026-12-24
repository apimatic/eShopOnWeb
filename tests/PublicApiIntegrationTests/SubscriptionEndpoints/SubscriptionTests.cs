using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private const string Shopper = "demouser@microsoft.com";
    private static readonly object Request = new { productHandle = "monthly", customerId = 999, email = "other@example.org" };

    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _host = null!;

    [TestInitialize]
    public void Start()
    {
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Maxio:BaseUrl", "https://billing.invalid/prefix")
            .UseSetting("Maxio:ProductFamilyHandle", "store")
            .UseSetting("Maxio:ApiKey", _billing.Key)
            .ConfigureServices(services => services.PostConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = _billing))));
        _host.ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    [TestCleanup]
    public void Stop() => _host.Dispose();

    private async Task<HttpClient> SignInAsync(string username = Shopper)
    {
        var client = _host.CreateClient();
        var result = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await result.Content.ReadFromJsonAsync<JsonObject>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!["token"]!.GetValue<string>());
        return client;
    }

    [TestMethod]
    public async Task RejectsAnonymousRequestsBeforeCallingBilling()
    {
        using var client = _host.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersActiveFamilyPlansAndValidatesBeforeCreatingCustomers()
    {
        using var client = await SignInAsync();
        var plans = (await client.GetFromJsonAsync<JsonObject>(Plans))!["plans"]!.AsArray();
        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("monthly", plans[0]!["handle"]!.GetValue<string>());
        Assert.AreEqual(1234, plans[0]!["priceInCents"]!.GetValue<int>());
        foreach (var handle in new[] { "", "retired", "outside", "missing" })
        {
            var response = await client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentSignupCreatesOnceAndReadsLiveAccountForTokenOwnerOnly()
    {
        using var client = await SignInAsync();
        Assert.AreEqual(0, (await client.GetFromJsonAsync<JsonObject>(Mine))!["subscriptions"]!.AsArray().Count);
        Assert.AreEqual(0, _billing.CustomerPosts);
        var results = await Task.WhenAll(client.PostAsJsonAsync(Subscribe, Request), client.PostAsJsonAsync(Subscribe, Request));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonObject>())!["subscription"]!;
            Assert.AreEqual(815, subscription["id"]!.GetValue<int>());
            Assert.AreEqual("active", subscription["state"]!.GetValue<string>());
            Assert.AreEqual(1010, subscription["plan"]!["priceInCents"]!.GetValue<int>());
            Assert.AreEqual(DateTimeOffset.Parse("2030-02-03T01:00:00-05:00"), subscription["nextBillingAt"]!.GetValue<DateTimeOffset>());
        }
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
        _billing.State = "past_due";
        var mine = (await client.GetFromJsonAsync<JsonObject>(Mine))!["subscriptions"]!.AsArray();
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual("past_due", mine[0]!["state"]!.GetValue<string>());
        using var other = await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<JsonObject>(Mine))!["subscriptions"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSignupResponseWithoutReplayingPosts()
    {
        using var client = await SignInAsync();
        _billing.LoseResponses = true;
        var response = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RateLimitPausesFurtherCallsAndDoesNotExposeProviderDetails()
    {
        using var client = await SignInAsync();
        _billing.Throttle = true;
        var response = await client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(1, _billing.Calls);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public string Key { get; } = Guid.NewGuid().ToString();
        public int Calls, CustomerPosts, SubscriptionPosts;
        public bool LoseResponses, Throttle;
        public string State = "active";
        private string? _reference;
        private readonly object _plan = new { handle = "monthly", name = "Membership", interval = 1, interval_unit = "month",
            price_in_cents = 1234, product_family = new { handle = "store" } };
        private object Customer => new { id = 37, reference = _reference };
        private object Subscription => new { subscription = new { id = 815, customer = Customer, product = _plan,
            product_price_in_cents = 1010, state = State, next_assessment_at = "2030-02-03T01:00:00-05:00", currency = "EUR" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")), request.Headers.Authorization!.ToString());
            if (Throttle)
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private detail") };
            }
            JsonObject? body = null;
            if (request.Method == HttpMethod.Post)
            {
                body = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                Assert.IsFalse(string.IsNullOrEmpty(body!["uniqueness_token"]?.GetValue<string>()));
            }
            switch (request.RequestUri.AbsolutePath)
            {
                case "/prefix/products.json":
                    if (request.RequestUri.Query.Contains("page=1&"))
                    {
                        return Json(Enumerable.Repeat(new { product = new { handle = "outside", product_family = new { handle = "elsewhere" } } }, 200));
                    }
                    return Json(new object[] { new { product = _plan }, new { product = new { handle = "retired",
                        archived_at = "2024-05-01T00:00:00Z", product_family = new { handle = "store" } } } });
                case "/prefix/customers/lookup.json":
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/customers.json":
                    Interlocked.Increment(ref CustomerPosts);
                    Assert.AreEqual(Shopper, body!["customer"]!["email"]!.GetValue<string>());
                    _reference = body["customer"]!["reference"]!.GetValue<string>();
                    return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer });
                case "/prefix/customers/37/subscriptions.json":
                    return Json(SubscriptionPosts == 0 ? Array.Empty<object>() : new[] { Subscription });
                case "/prefix/subscriptions.json":
                    Assert.AreEqual(37, body!["subscription"]!["customer_id"]!.GetValue<int>());
                    Assert.AreEqual("monthly", body["subscription"]!["product_handle"]!.GetValue<string>());
                    await Task.Delay(30, ct);
                    Interlocked.Increment(ref SubscriptionPosts);
                    if (LoseResponses) throw new HttpRequestException();
                    return Json(Subscription);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
