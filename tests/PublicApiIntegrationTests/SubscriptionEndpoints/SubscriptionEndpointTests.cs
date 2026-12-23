using System;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _host = null!;

    [TestInitialize]
    public void Initialize()
    {
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "unit-test-only",
                    ["Maxio:Subdomain"] = "ignored",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                    ["Maxio:ProductFamilyHandle"] = "books"
                }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
    }

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private async Task<HttpClient> LoginAsync(string username = "demouser@microsoft.com")
    {
        var client = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
        var login = await client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        using var client = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        await client.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions",
            new { planHandle = "monthly" })).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task ListsEligiblePlansAndRejectsInvalidSelectionBeforeCreatingCustomer()
    {
        using var client = await LoginAsync();
        var plans = await client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        var plan = plans!.Plans.Single();
        Assert.AreEqual("monthly", plan.Handle);
        Assert.AreEqual(1500L, plan.PriceInCents);
        Assert.AreEqual("CAD", plan.Currency);
        foreach (var planHandle in new[] { " ", "unknown", "retired", "needs-card", "other-family" })
        {
            var result = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle });
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        }
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneEnrollmentAndReadsLiveCustomerScopedData()
    {
        using var client = await LoginAsync();
        var before = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerWrites);

        var body = new { planHandle = "monthly", customerId = 99, email = "somebody@example.org" };
        var responses = await Task.WhenAll(client.PostAsJsonAsync("/api/subscriptions", body),
            client.PostAsJsonAsync("/api/subscriptions", body));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var subscription = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
            Assert.AreEqual(34L, subscription.Id);
            Assert.AreEqual("monthly", subscription.PlanHandle);
            Assert.AreEqual(1200L, subscription.PriceInCents);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), subscription.NextBillingDate);
        }

        _maxio.State = "past_due";
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual("past_due", mine!.Subscriptions.Single().State);
        using var other = await LoginAsync("admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions?customerId=12");
        Assert.AreEqual(0, theirs!.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UsesInvoiceCollectionOnLegacySites()
    {
        using var client = await LoginAsync();
        _maxio.RelationshipInvoicing = false;
        var result = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.Created, result.StatusCode);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 503)]
    public async Task FailedCustomerLookupNeverCausesAWrite(int upstream, int expected)
    {
        using var client = await LoginAsync();
        _maxio.LookupFailure = (HttpStatusCode)upstream;
        var result = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });
        Assert.AreEqual((HttpStatusCode)expected, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RecoversCustomerRaceAndLostSubscriptionResponseWithoutReposting()
    {
        using var client = await LoginAsync();
        _maxio.ConcurrentCustomer = true;
        _maxio.LostResponse = true;
        var result = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(34L, (await result.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnerAndRedactsProviderErrors()
    {
        using var client = await LoginAsync();
        _maxio.Reject = true;
        var result = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));

        _maxio.Reject = false;
        _maxio.WrongOwner = true;
        result = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string State = "active";
        public bool ConcurrentCustomer;
        public bool LostResponse;
        public bool Reject;
        public bool WrongOwner;
        public bool RelationshipInvoicing = true;
        public HttpStatusCode? LookupFailure;
        private string? _customerReference;
        private string? _subscriptionReference;

        private static object Product(string handle = "monthly", string family = "books",
            string? archived = null, bool card = false) => new
        {
            handle, name = "Book club", price_in_cents = 1500, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived, require_credit_card = card
        };

        private object Customer => new { id = WrongOwner ? 99 : 12, reference = _customerReference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 34, reference = _subscriptionReference, customer = Customer, product = Product(),
                product_price_in_cents = 1200, currency = "CAD", state = State,
                next_assessment_at = "2030-02-01T00:00:00Z", current_period_ends_at = "2030-01-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("unit-test-only:x"));
            Assert.IsTrue(request.Headers.Authorization?.Parameter == expected);
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = RelationshipInvoicing } });
                case ("GET", "/prefix/product_families/handle:books/products.json"):
                    return Json(new[]
                    {
                        Product(), Product("other-family", "games"), Product("needs-card", card: true),
                        Product("retired", archived: "2020-10-10T00:00:00Z")
                    }.Select(product => new { product }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupFailure.HasValue)
                        return Json("private", LookupFailure.Value);
                    return _customerReference != null && uri.Query == $"?reference={_customerReference}"
                        ? Json(new { customer = new { id = 12, reference = _customerReference } })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    await Task.Delay(25, ct);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    Assert.IsTrue(!string.IsNullOrWhiteSpace(_customerReference));
                    return ConcurrentCustomer
                        ? Json(new { errors = new { customer = "already exists" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/12/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(12, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual(RelationshipInvoicing ? "remittance" : "invoice",
                        sub.GetProperty("payment_collection_method").GetString());
                    if (Reject)
                        return Json(new { errors = new[] { "private" } }, HttpStatusCode.UnprocessableEntity);
                    _subscriptionReference = sub.GetProperty("reference").GetString();
                    if (LostResponse)
                        throw new HttpRequestException("connection closed");
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected Maxio operation");
            }
        }
    }
}
