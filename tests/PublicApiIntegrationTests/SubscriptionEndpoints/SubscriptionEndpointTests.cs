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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void SetUp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ProductFamilyHandle"] = "membership",
                ["Maxio:BaseUrl"] = "https://example.invalid/prefix"
            }));
            builder.ConfigureServices(services => services.AddHttpClient("Maxio").ConfigurePrimaryHttpMessageHandler(() => _provider));
        });
    }

    [TestCleanup]
    public void TearDown() => _factory.Dispose();

    private async Task<HttpClient> LoginAsync(string username = "demouser@microsoft.com")
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return client;
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithAnIdentityCookie()
    {
        using var client = await LoginAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "gold" })).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableFamilyPlansAndValidatesBeforeWriting()
    {
        using var client = await LoginAsync();
        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var plan = plans!.Plans.Single();
        Assert.AreEqual("gold", plan.Handle);
        Assert.AreEqual(1749L, plan.PriceInCents);
        Assert.AreEqual("CAD", plan.Currency);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", new { productHandle = " " })).StatusCode);
        foreach (var productHandle in new[] { "retired", "card", "foreign", "missing" })
        {
            var response = await client.PostAsJsonAsync("api/subscriptions", new { productHandle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOneEnrollmentAndAccountReflectsProviderChanges()
    {
        using var client = await LoginAsync();
        var request = new { productHandle = "gold", customerId = 987, email = "not-me@example.org", userId = "another" };
        var results = await Task.WhenAll(client.PostAsJsonAsync("api/subscriptions", request), client.PostAsJsonAsync("api/subscriptions", request));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var response in results)
        {
            var result = await response.Content.ReadFromJsonAsync<SubscribeResponse>();
            Assert.AreEqual(701L, result!.Subscription.Id);
        }
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);

        _provider.State = "past_due";
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("past_due", subscription.State);
        Assert.AreEqual(1299L, subscription.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2032-01-10T12:00:00Z"), subscription.NextBillingDate);

        using var other = await LoginAsync("admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions?customerId=42");
        Assert.AreEqual(0, theirs!.Subscriptions.Count);
        Assert.AreEqual(1, _provider.CustomerWrites);
    }

    [TestMethod]
    public async Task ResolvesDuplicateReferenceFromAnotherWriterButRejectsWrongOwner()
    {
        using var client = await LoginAsync();
        _provider.WriteResult = HttpStatusCode.UnprocessableEntity;
        var request = new { productHandle = "gold" };
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        _provider.OwnerId = 987;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task FailedCustomerLookupDoesNotCreateAndRealRejectionIsNotAReplay()
    {
        using var client = await LoginAsync();
        var request = new { productHandle = "gold" };
        _provider.RateLimited = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);

        _provider.RateLimited = false;
        _provider.WriteResult = HttpStatusCode.UnprocessableEntity;
        _provider.SaveEnrollment = false;
        var response = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider detail"));
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostResponseIsRecoveredOnRetryWithoutAnotherWrite()
    {
        using var client = await LoginAsync();
        _provider.WriteResult = HttpStatusCode.InternalServerError;
        var request = new { productHandle = "gold" };
        var failed = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private provider detail"));
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool RateLimited;
        public bool SaveEnrollment = true;
        public int OwnerId = 42;
        public string State = "active";
        public HttpStatusCode WriteResult = HttpStatusCode.Created;

        private static object Plan(string handle, string family = "membership", string? archived = null, bool card = false) => new
        {
            handle, name = "Gold", price_in_cents = 1749, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived, require_credit_card = card
        };

        private object Customer => new { id = 42, reference = _customerReference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 701, reference = _subscriptionReference, product = Plan("gold"), product_price_in_cents = 1299,
                customer = new { id = OwnerId, reference = _customerReference }, currency = "CAD", state = State,
                next_assessment_at = "2032-01-10T12:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("example.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Headers.Authorization?.ToString());
            switch ($"{request.Method} {uri.AbsolutePath}")
            {
                case "GET /prefix/site.json":
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case "GET /prefix/product_families/handle:membership/products.json":
                    return Json(new[] { Plan("gold"), Plan("retired", archived: "2020-01-01T00:00:00Z"), Plan("card", card: true), Plan("foreign", "other") }
                        .Select(product => new { product }));
                case "GET /prefix/customers/lookup.json":
                    if (RateLimited) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    return _customerReference != null && uri.Query == $"?reference={_customerReference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    return Json(new { customer = Customer });
                case "GET /prefix/subscriptions/lookup.json":
                    return _subscriptionReference != null && uri.Query == $"?reference={_subscriptionReference}"
                        ? Json(Subscription) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("gold", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    if (SaveEnrollment) _subscriptionReference = subscription.GetProperty("reference").GetString();
                    return WriteResult == HttpStatusCode.Created ? Json(Subscription) :
                        new HttpResponseMessage(WriteResult) { Content = new StringContent("private provider detail") };
                case "GET /prefix/customers/42/subscriptions.json":
                    return Json(new[] { Subscription });
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
