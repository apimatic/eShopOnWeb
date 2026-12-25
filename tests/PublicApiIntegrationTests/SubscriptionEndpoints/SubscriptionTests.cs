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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ApiKey = "fixture-key";
                    options.ProductFamilyHandle = "editions";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "weekly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, customerId = 123, email = "other@example.org" });

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithLoginCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task CatalogAndSignupUseSameAvailablePlansBeforeAnyWrites()
    {
        await SignInAsync();
        var catalog = await _client.GetFromJsonAsync<PlanCatalog>("api/subscription-plans");
        Assert.AreEqual("EUR", catalog!.Currency);
        Assert.AreEqual(new SubscriptionPlan("weekly", "Weekly", 1200, 7, "day"), catalog.Plans.Single());
        foreach (var handle in new[] { " ", "archived", "card", "foreign", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentClicksReturnOneEnrollmentAndOnlyItsOwnerSeesLiveState()
    {
        await SignInAsync();
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        foreach (var result in results)
        {
            var enrollment = await result.Content.ReadFromJsonAsync<Enrollment>();
            Assert.AreEqual(result.StatusCode == HttpStatusCode.Created, enrollment!.Created);
            Assert.AreEqual(87L, enrollment.Subscription.Id);
            Assert.AreEqual(1200L, enrollment.Subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2027-01-10T00:00:00Z"), enrollment.Subscription.NextBillingDate);
        }
        _maxio.State = "canceled";
        var mine = await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual("canceled", mine!.Subscriptions.Single().State);
        await SignInAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions?customerId=71");
        Assert.AreEqual(0, other!.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task RecoversFromConcurrentCustomerAndSubscriptionCreation()
    {
        await SignInAsync();
        _maxio.SimulateConflict = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(87L, (await response.Content.ReadFromJsonAsync<Enrollment>())!.Subscription.Id);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task AmbiguousTimeoutIsResolvedByReadingMaxioRatherThanChargingAgain()
    {
        await SignInAsync();
        _maxio.TimeoutAfterSignup = true;
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await SubscribeAsync()).StatusCode);
        var retry = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.IsFalse((await retry.Content.ReadFromJsonAsync<Enrollment>())!.Created);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConsumedTokenWithoutAnEnrollmentIsNotSuccess()
    {
        await SignInAsync();
        _maxio.Unconfirmed = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.Tokens.Distinct().Count());
    }

    [TestMethod]
    public async Task FailedLookupIsNotAnAbsentCustomerAndDoesNotLeakProviderErrors()
    {
        await SignInAsync();
        _maxio.FailLookup = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private error"));
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }

    private class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerPosts, SubscriptionPosts;
        public bool SimulateConflict, FailLookup, TimeoutAfterSignup, Unconfirmed;
        public readonly System.Collections.Generic.List<Guid> Tokens = new();
        public string State = "active";
        private string? _reference;
        private string? _subscriptionReference;

        private static object Product(string handle, string family = "editions", bool card = false, string? archived = null) =>
            new { handle, name = "Weekly", product_family = new { handle = family }, price_in_cents = 1200,
                interval = 7, interval_unit = "day", require_credit_card = card, archived_at = archived };

        private object Customer => new { id = 71, reference = _reference };
        private object Subscription => new { subscription = new { id = 87, reference = _subscriptionReference,
            customer = Customer, state = State, product = Product("weekly"), currency = "EUR", next_assessment_at = "2027-01-10T00:00:00Z" } };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:X")), request.Headers.Authorization!.ToString());
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/prefix/product_families/handle:editions/products.json"):
                    var products = new[] { Product("weekly"), Product("card", card: true), Product("foreign", "other"),
                        Product("archived", archived: "2025-01-01T00:00:00Z") };
                    return Json(products.Select(product => new { product }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (FailLookup) return Json("private error", HttpStatusCode.Unauthorized);
                    return request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return SimulateConflict ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/71/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    await Task.Delay(30, cancellationToken);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(71, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("weekly", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    Tokens.Add(body.GetProperty("uniqueness_token").GetGuid());
                    if (Unconfirmed) return new HttpResponseMessage(HttpStatusCode.Conflict);
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    Assert.AreEqual(Tokens.Last().ToString(), _subscriptionReference);
                    if (TimeoutAfterSignup) throw new TaskCanceledException();
                    return SimulateConflict ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
