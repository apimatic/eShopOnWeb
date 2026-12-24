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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Shopper = "demouser@microsoft.com";
    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "dummy";
                options.BaseUrl = "https://billing.invalid/prefix";
                options.Subdomain = null;
                options.ProductFamilyHandle = "sample-family";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _handler);
        }));
        _client = _factory.CreateClient(ProgramTest.HttpsOptions);
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private async Task AuthenticateAsync(string username = Shopper)
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithSignInCookie()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(0, _handler.Calls);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyPlansCanBePurchased()
    {
        await AuthenticateAsync();
        var plans = await _client.GetFromJsonAsync<ListPlansResponse>("api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("annual", "Annual", 9900, "EUR", 12, "month"), plans!.Plans.Single());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        foreach (var productHandle in new[] { "other-family", "archived", "card-only", "unknown" })
        {
            var response = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.AreEqual(0, _handler.CustomerWrites);
        Assert.AreEqual(0, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndOnlyTheShopperSeesTheLiveSubscription()
    {
        await AuthenticateAsync();
        var request = new { productHandle = "annual", customerId = 999, email = "spoof@example.org" };
        var responses = await Task.WhenAll(_client.PostAsJsonAsync("api/subscriptions", request),
            _client.PostAsJsonAsync("api/subscriptions", request));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var created = await responses[0].Content.ReadFromJsonAsync<Enrollment>();
        var replay = await responses[1].Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual(created!.Subscription, replay!.Subscription);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        Assert.AreEqual(8700L, created.Subscription.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-01T10:00:00Z"), created.Subscription.NextBillingDate);

        _handler.State = "on_hold";
        var mine = await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription with { State = "on_hold" }, mine!.Subscriptions.Single());
        await AuthenticateAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions?customerId=42");
        Assert.AreEqual(0, other!.Subscriptions.Count);
        Assert.AreEqual(1, _handler.CustomerWrites);
    }

    [TestMethod]
    public async Task ConflictingCreatesAreReconciledByReference()
    {
        await AuthenticateAsync();
        _handler.SimulateOtherWriter = true;
        var response = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var enrollment = await response.Content.ReadFromJsonAsync<Enrollment>();
        Assert.IsFalse(enrollment!.Created);
        Assert.AreEqual(123L, enrollment.Subscription.Id);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LookupFailureDoesNotCreateOrLeakProviderResponse()
    {
        await AuthenticateAsync();
        _handler.FailLookup = true;
        var response = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(0, _handler.CustomerWrites);
    }

    [TestMethod]
    public async Task RetryAfterLostCreateResponseReadsTheCommittedSubscription()
    {
        await AuthenticateAsync();
        _handler.LoseCreateResponse = true;
        var request = new { productHandle = "annual" };
        var first = await _client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var retry = await _client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MismatchedSubscriptionOwnerIsNeverReturned()
    {
        await AuthenticateAsync();
        _handler.WrongOwner = true;
        var response = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool FailLookup, SimulateOtherWriter, LoseCreateResponse, WrongOwner;
        public string State = "active";
        private string? _customerReference, _subscriptionReference;
        private object Customer => new { id = 42, reference = _customerReference };
        private static object Product => new { handle = "annual", name = "Annual", price_in_cents = 9900, interval = 12,
            interval_unit = "month", product_family = new { handle = "sample-family" } };
        private object Subscription => new { subscription = new { id = 123, reference = _subscriptionReference,
            customer = WrongOwner ? new { id = 999, reference = "different-user" } : Customer,
            product = Product, state = State, product_price_in_cents = 8700, currency = "EUR", next_assessment_at = "2030-01-01T10:00:00Z" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("dummy:X")), request.Headers.Authorization!.ToString());
            switch (uri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Ok(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case "/prefix/product_families/handle:sample-family/products.json":
                    var family = new { handle = "sample-family" };
                    return Ok(new object[] {
                        new { product = Product },
                        new { product = new { handle = "other-family", product_family = new { handle = "elsewhere" } } },
                        new { product = new { handle = "archived", product_family = family, archived_at = "2020-01-01T00:00:00Z" } },
                        new { product = new { handle = "card-only", product_family = family, require_credit_card = true } }
                    });
                case "/prefix/customers/lookup.json":
                    if (FailLookup) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private details") };
                    return uri.Query == "?reference=" + _customerReference ? Ok(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case "/prefix/customers.json":
                    CustomerWrites++;
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    return SimulateOtherWriter ? new(HttpStatusCode.UnprocessableEntity) : Ok(new { customer = Customer });
                case "/prefix/subscriptions/lookup.json":
                    return uri.Query == "?reference=" + _subscriptionReference ? Ok(Subscription) : new(HttpStatusCode.NotFound);
                case "/prefix/subscriptions.json":
                    SubscriptionWrites++;
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    if (LoseCreateResponse) throw new HttpRequestException("Connection dropped after commit");
                    return SimulateOtherWriter ? new(HttpStatusCode.UnprocessableEntity) : Ok(Subscription);
                case "/prefix/customers/42/subscriptions.json":
                    return Ok(new[] { Subscription });
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }

        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
