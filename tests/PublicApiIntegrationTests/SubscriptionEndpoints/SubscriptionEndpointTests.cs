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
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = _handler.Key,
                ["Maxio:BaseUrl"] = "https://billing.invalid/gateway",
                ["Maxio:Subdomain"] = "ignored",
                ["Maxio:ProductFamilyHandle"] = "memberships"
            }));
            builder.ConfigureTestServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _handler));
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync() => _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly" });

    private async Task<SubscriptionDetails[]> MineAsync()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        return result.GetProperty("subscriptions").Deserialize<SubscriptionDetails[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [TestMethod]
    public async Task RequiresBearerAndRejectsCallerSuppliedIdentity()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        await SignInAsync();
        var spoofed = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", customerId = 111 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoofed.StatusCode);
        var empty = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "  " });
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.AreEqual(0, _handler.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleFamilyProductsBeforeAnyWrites()
    {
        await SignInAsync();
        var response = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = response.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1200, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());
        foreach (var productHandle in new[] { "other", "old", "card", "missing" })
        {
            var rejected = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle });
            Assert.AreEqual(HttpStatusCode.NotFound, rejected.StatusCode);
        }
        Assert.AreEqual(0, _handler.CustomerWrites);
        Assert.AreEqual(0, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentPostsEnrollOnceAndOnlyOwnerSeesLiveStateAndContractPrice()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MineAsync()).Length);
        Assert.AreEqual(0, _handler.CustomerWrites);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var response in results)
        {
            var enrollment = await response.Content.ReadFromJsonAsync<Enrollment>();
            Assert.AreEqual(response.StatusCode == HttpStatusCode.Created, enrollment!.Created);
            Assert.AreEqual(456L, enrollment.Subscription.Id);
            Assert.AreEqual(1100L, enrollment.Subscription.Plan.PriceInCents);
            Assert.AreEqual("active", enrollment.Subscription.State);
            Assert.AreEqual(DateTimeOffset.Parse("2030-01-12T12:00:00Z"), enrollment.Subscription.NextBillingDate);
        }
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        _handler.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync()).Single().State);
        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Length);
    }

    [TestMethod]
    public async Task ResolvesDuplicateReferenceRacesByReadingBackTheWinner()
    {
        await SignInAsync();
        _handler.LoseRace = true;
        var result = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadFromJsonAsync<Enrollment>())!.Created);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotReplayAmbiguousWriteAndReconcilesOnNextRequest()
    {
        await SignInAsync();
        _handler.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotLeakProviderErrorsOrMistakeFailedLookupsForMissingCustomers()
    {
        await SignInAsync();
        _handler.FailLookup = true;
        var result = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains(_handler.Key));
        Assert.AreEqual(0, _handler.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString("N");
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool LoseRace, LoseResponse, FailLookup;
        public string State = "active";
        private string? _reference;
        private object Customer => new { id = 123, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 456, state = State, customer = Customer, product = Product("monthly"), currency = "EUR",
                product_price_in_cents = 1100, next_assessment_at = "2030-01-12T12:00:00Z", payment_collection_method = "remittance"
            }
        };

        private static object Product(string handle) => new
        {
            handle, name = "Monthly", price_in_cents = 1200, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "other" ? "other-family" : "memberships" },
            require_credit_card = handle == "card", archived_at = handle == "old" ? "2020-02-03T00:00:00Z" : null
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var url = request.RequestUri!;
            Assert.AreEqual("billing.invalid", url.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":x")), request.Headers.Authorization!.ToString());
            switch (request.Method.Method, url.AbsolutePath)
            {
                case ("GET", "/gateway/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/gateway/product_families/handle:memberships/products.json"):
                    return Json(new[] { "monthly", "other", "card", "old" }.Select(h => new { product = Product(h) }));
                case ("GET", "/gateway/customers/lookup.json"):
                    if (FailLookup) return Json(new { error = Key }, HttpStatusCode.Unauthorized);
                    return _reference != null && url.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/gateway/customers.json"):
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    CustomerWrites++;
                    return LoseRace ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer }, HttpStatusCode.Created);
                case ("GET", "/gateway/customers/123/subscriptions.json"):
                    return Json(SubscriptionWrites == 0 ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/gateway/subscriptions.json"):
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual(123, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrEmpty(subscription.GetProperty("reference").GetString()));
                    SubscriptionWrites++;
                    if (LoseResponse) throw new HttpRequestException();
                    return LoseRace ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new AssertFailedException("Unexpected billing request");
            }
        }
    }
}
