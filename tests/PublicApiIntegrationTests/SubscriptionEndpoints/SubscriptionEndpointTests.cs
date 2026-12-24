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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private const string Shopper = "demouser@microsoft.com";
    private static readonly object Selection = new { productHandle = "annual", customerId = 888, email = "other@example.org" };

    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(o =>
                {
                    o.ApiKey = "fixture-key";
                    o.BaseUrl = "https://billing.example.org/prefix";
                    o.Subdomain = "";
                    o.ProductFamilyHandle = "memberships";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void CleanUp() => _app.Dispose();

    private async Task<HttpClient> LoginAsync(string username = Shopper)
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var login = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithAuthenticationCookie()
    {
        using var client = await LoginAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyEligiblePlansAndValidatesBeforeWriting()
    {
        using var client = await LoginAsync();
        var plans = await client.GetFromJsonAsync<ListPlansResponse>(Plans);
        Assert.AreEqual(new SubscriptionPlan("annual", "Annual", 2500, "EUR", 12, "month"), plans!.Plans.Single());
        foreach (var handle in new[] { "", "  ", "unknown", "archived", "foreign", "card" })
        {
            var response = await client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, handle);
        }
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndReadsLiveStateForTokenOwnerOnly()
    {
        using var client = await LoginAsync();
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        var responses = await Task.WhenAll(client.PostAsJsonAsync(Subscribe, Selection), client.PostAsJsonAsync(Subscribe, Selection));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var first = await responses[0].Content.ReadFromJsonAsync<Enrollment>();
        var second = await responses[1].Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual(first!.Subscription, second!.Subscription);
        Assert.AreNotEqual(first.Created, second.Created);
        Assert.AreEqual(2400L, first.Subscription.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2028-05-02T02:00:00Z"), first.Subscription.NextBillingDate);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);

        _maxio.State = "canceled";
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine);
        Assert.AreEqual(first.Subscription with { State = "canceled" }, mine!.Subscriptions.Single());
        using var other = await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptionsResponse>(Mine + "?customerId=42"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesUniquenessRacesWithAnotherInstance()
    {
        using var client = await LoginAsync();
        _maxio.CompetingWriter = true;
        var response = await client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadFromJsonAsync<Enrollment>())!.Created);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RetryAfterLostResponseRecoversWithoutNewWrites()
    {
        using var client = await LoginAsync();
        _maxio.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LookupFailureCannotTriggerCreationOrLeakProviderDetails()
    {
        using var client = await LoginAsync();
        _maxio.LookupFailure = true;
        var response = await client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectedEnrollmentWithoutAWinnerIsNotReportedAsSuccess()
    {
        using var client = await LoginAsync();
        _maxio.RejectEnrollment = true;
        var response = await client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RefusesSubscriptionsWithMismatchedOwnership()
    {
        using var client = await LoginAsync();
        (await client.PostAsJsonAsync(Subscribe, Selection)).EnsureSuccessStatusCode();
        _maxio.WrongOwner = true;
        var response = await client.GetAsync(Mine);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Annual"));
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, CustomerPosts, SubscriptionPosts;
        public bool CompetingWriter, LookupFailure, LoseResponse, RejectEnrollment, WrongOwner;
        public string State = "active";
        private string? _reference;
        private object Customer => new { id = 42, reference = _reference };
        private object Subscription => new
        {
            id = 123, customer = WrongOwner ? new { id = 99, reference = "different" } : Customer,
            product = Product("annual"), state = State,
            currency = "EUR", product_price_in_cents = 2400, next_assessment_at = "2028-05-02T02:00:00Z"
        };

        private static object Product(string handle) => new
        {
            handle, name = "Annual", price_in_cents = 2500, interval = 12, interval_unit = "month",
            product_family = new { handle = handle == "foreign" ? "other" : "memberships" },
            require_credit_card = handle == "card", archived_at = handle == "archived" ? "2020-01-01T00:00:00Z" : null
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.org", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:X")), request.Headers.Authorization?.ToString());
            switch ((request.Method.Method, uri.AbsolutePath))
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/prefix/product_families/handle:memberships/products.json"):
                    return Json(new[] { "foreign", "archived", "annual", "card" }.Select(h => new { product = Product(h) }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupFailure) return new(HttpStatusCode.Unauthorized) { Content = new StringContent("sensitive") };
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return CompetingWriter ? new(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/42/subscriptions.json"):
                    return SubscriptionPosts == 0 || RejectEnrollment ? Json(Array.Empty<object>()) : Json(new[] { new { subscription = Subscription } });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    if (RejectEnrollment) return new(HttpStatusCode.UnprocessableEntity);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(sub.GetProperty("reference").GetString()));
                    if (LoseResponse) throw new HttpRequestException();
                    return CompetingWriter ? new(HttpStatusCode.UnprocessableEntity) : Json(new { subscription = Subscription });
                default:
                    throw new AssertFailedException("Unexpected billing request");
            }
        }
    }
}
