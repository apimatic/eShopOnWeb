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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = _provider.Key,
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ProductFamilyHandle"] = "members",
                ["Maxio:BaseUrl"] = "https://billing.invalid/prefix"
            }));
            builder.ConfigureServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _provider));
        });
        _client = _app.CreateClient(ProgramTest.ClientOptions());
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleFamilyProductsAndRejectsCallerSuppliedIdentityBeforeWriting()
    {
        await SignInAsync();
        var response = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = response.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1350, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync("  ")).StatusCode);
        var spoofed = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", customerId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoofed.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync("foreign")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync("archived")).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOnceAndAccountReflectsCurrentBillingStateOnlyForOwner()
    {
        await SignInAsync();
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(await results[0].Content.ReadAsStringAsync(), await results[1].Content.ReadAsStringAsync());
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);

        _provider.State = "past_due";
        var mine = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        var sub = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("past_due", sub.GetProperty("state").GetString());
        Assert.AreEqual(1200, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("2030-08-08T00:00:00+00:00", sub.GetProperty("nextBillingAt").GetString());
        Assert.IsFalse(sub.TryGetProperty("customer", out _));
        await SignInAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerWrites);
    }

    [TestMethod]
    public async Task ReconcilesCustomerConflictAndLostSubscriptionResponseWithoutRepeatingWrites()
    {
        await SignInAsync();
        _provider.LoseResponses = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(77, result.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RateLimitIsSanitizedAndPausesFurtherRequests()
    {
        await SignInAsync();
        _provider.RateLimited = true;
        var response = await _client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(_provider.Key));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.Calls);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString();
        public int Calls, CustomerWrites, SubscriptionWrites;
        public string State = "active";
        public bool LoseResponses, RateLimited;
        private string? _reference;
        private object Customer => new { id = 42, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 77, customer = Customer, product = Product(), product_price_in_cents = 1200,
                state = State, next_assessment_at = "2030-08-08T00:00:00Z", currency = "EUR"
            }
        };

        private static object Product(string handle = "monthly", string family = "members", bool archived = false) => new
        {
            handle, name = "Membership", product_family = new { handle = family }, price_in_cents = 1350,
            interval = 1, interval_unit = "month", archived_at = archived ? "2022-01-01T00:00:00Z" : null
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")), request.Headers.Authorization?.ToString());
            if (RateLimited) return Json(new { errors = new[] { Key } }, HttpStatusCode.TooManyRequests);

            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/prefix/product_families/handle:members/products.json":
                        return Json(new[] { new { product = Product() }, new { product = Product("foreign", "other") },
                            new { product = Product("archived", archived: true) } });
                    case "/prefix/customers/lookup.json":
                        return _reference != null && uri.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/42/subscriptions.json":
                        return Json(SubscriptionWrites == 0 ? Array.Empty<object>() : new[] { Subscription });
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var data = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            Assert.IsFalse(string.IsNullOrWhiteSpace(data.GetProperty("uniqueness_token").GetString()));
            if (uri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = data.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                await Task.Delay(30, cancellationToken);
                _reference = customer.GetProperty("reference").GetString();
                return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer }, HttpStatusCode.Created);
            }
            Assert.AreEqual("/prefix/subscriptions.json", uri.AbsolutePath);
            var subscription = data.GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref SubscriptionWrites);
            if (LoseResponses) throw new HttpRequestException();
            return Json(Subscription, HttpStatusCode.Created);
        }
    }
}
