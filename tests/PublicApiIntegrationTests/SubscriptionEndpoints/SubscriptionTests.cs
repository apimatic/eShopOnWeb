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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(o =>
            {
                o.ApiKey = _maxio.TestKey;
                o.ProductFamilyHandle = "sample-family";
                o.Subdomain = null;
                o.BaseUrl = "https://billing.invalid/prefix";
            });
            services.AddHttpClient(nameof(MaxioApi)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _client = ProgramTest.CreateClient(_app);
    }

    [TestCleanup]
    public void TearDown()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithLoginCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleFamilyProductsAndValidatesBeforeWriting()
    {
        await LoginAsync();
        var result = await _client.GetFromJsonAsync<PlansResponse>("api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("studio", "Studio", 1234, 2, "month"), result!.Plans.Single());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync("  ")).StatusCode);
        foreach (var item in new[] { "archived", "card", "outside", "missing" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(item)).StatusCode);
        Assert.AreEqual(0, (await AccountAsync()).Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndSubscriptionAndAccountIsPrivateAndLive()
    {
        await LoginAsync();
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var first = await responses[0].Content.ReadFromJsonAsync<Enrollment>();
        var second = await responses[1].Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual(first!.Subscription, second!.Subscription);
        Assert.AreEqual(800, first.Subscription.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2031-02-03T12:30:00-05:00"), first.Subscription.NextBillingDate);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        _maxio.State = "past_due";
        var current = (await AccountAsync()).Subscriptions.Single();
        Assert.AreEqual(first.Subscription.Id, current.Id);
        Assert.AreEqual("past_due", current.State);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await AccountAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesAConcurrentCustomerAndLostSignupResponseWithoutPostingAgain()
    {
        await LoginAsync();
        _maxio.LoseResponses = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual((await AccountAsync()).Subscriptions.Single(), result!.Subscription);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow(422, 422)]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 503)]
    public async Task MapsUpstreamFailuresWithoutExposingProviderText(int upstream, int expected)
    {
        await LoginAsync();
        _maxio.Error = (HttpStatusCode)upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private error"));
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "studio") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle, customerId = 42, email = "ignored@example.org" });

    private async Task<MySubscriptionsResponse> AccountAsync() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!;

    // A stateful HTTP boundary: the real endpoints, JWT, options, serialization and billing logic all run.
    private sealed class BillingHandler : HttpMessageHandler
    {
        public string TestKey { get; } = Guid.NewGuid().ToString();
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool LoseResponses;
        public HttpStatusCode? Error;
        public string State = "active";
        private string? _reference;
        private bool _subscribed;
        private object Customer => new { id = 71, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 99, customer = Customer, product = Product("studio"), state = State,
                product_price_in_cents = 800, currency = "EUR", next_assessment_at = "2031-02-03T12:30:00-05:00"
            }
        };

        private static object Product(string handle) => new
        {
            handle, name = "Studio", interval = 2, interval_unit = "month", price_in_cents = 1234,
            product_family = new { handle = handle == "outside" ? "other" : "sample-family" },
            archived_at = handle == "archived" ? "2020-04-03T03:00:00Z" : null, require_credit_card = handle == "card"
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(TestKey + ":x")), request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            var path = request.RequestUri.PathAndQuery;
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/prefix/product_families/handle:sample-family/products.json?page=1&per_page=200":
                        return Json(Enumerable.Repeat(new { product = Product("archived") }, 200));
                    case "/prefix/product_families/handle:sample-family/products.json?page=2&per_page=200":
                        return Json(new[] { "studio", "card", "outside" }.Select(h => new { product = Product(h) }));
                    case "/prefix/customers/71/subscriptions.json":
                        return Json(_subscribed ? new[] { Subscription } : Array.Empty<object>());
                }
                if (path.StartsWith("/prefix/customers/lookup.json?reference=eshop-"))
                    return _reference != null && path.EndsWith("=" + _reference)
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                return LoseResponses ? Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity)
                    : Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionWrites);
            var signup = body.GetProperty("subscription");
            Assert.AreEqual(71, signup.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("studio", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            if (Error.HasValue) return Json(new { errors = new[] { "private error" } }, Error.Value);
            await Task.Delay(30, cancellationToken);
            _subscribed = true;
            if (LoseResponses) throw new HttpRequestException();
            return Json(Subscription, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
