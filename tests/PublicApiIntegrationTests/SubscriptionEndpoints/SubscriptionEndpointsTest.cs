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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Shopper = "demouser@microsoft.com";
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "membership",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/prefix"
                }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing));
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string username = Shopper)
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "starter") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<ShopperSubscription[]> MineAsync()
    {
        var response = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        return response.GetProperty("subscriptions").Deserialize<ShopperSubscription[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerAuthentication()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task OnlyEligibleFamilyProductsCanBePurchased()
    {
        await SignInAsync();
        var response = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = response.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("starter", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(1800, plan.GetProperty("priceInCents").GetInt32());

        foreach (var handle in new[] { "archived", "card", "foreign", "STARTER" })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var injected = await _client.PostAsJsonAsync("/api/subscriptions",
            new { productHandle = "starter", customerId = 72, email = "foreign@example.org" });
        Assert.AreEqual(HttpStatusCode.BadRequest, injected.StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnceAndReadLiveAccountData()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MineAsync()).Length);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(49, json.GetProperty("subscription").GetProperty("id").GetInt32());
        }
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);

        _billing.State = "past_due";
        var subscription = (await MineAsync()).Single();
        Assert.AreEqual("past_due", subscription.State);
        Assert.AreEqual(1650L, subscription.Plan.PriceInCents);
        Assert.AreEqual("CAD", subscription.Plan.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-02T01:00:00Z"), subscription.NextBillingDate);
        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Length);
    }

    [TestMethod]
    public async Task CustomerRaceRecoversByReferenceAndRejectsMismatchedOwnership()
    {
        await SignInAsync();
        _billing.CustomerWriteResult = HttpStatusCode.Conflict;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        _billing.WrongOwner = true;
        var response = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("other-customer"));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict, HttpStatusCode.OK)]
    [DataRow(HttpStatusCode.UnprocessableEntity, HttpStatusCode.OK)]
    [DataRow(HttpStatusCode.GatewayTimeout, HttpStatusCode.ServiceUnavailable)]
    public async Task RetryFindsSubscriptionAfterAmbiguousWrite(HttpStatusCode upstream, HttpStatusCode expected)
    {
        await SignInAsync();
        _billing.WriteResult = upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict)]
    [DataRow(HttpStatusCode.UnprocessableEntity)]
    public async Task FailedSignupDoesNotReportSuccess(HttpStatusCode status)
    {
        await SignInAsync();
        _billing.WriteResult = status;
        _billing.SaveSubscription = false;
        var response = await SubscribeAsync();
        Assert.AreEqual(status, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, (await MineAsync()).Length);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        private bool _enrolled;
        public int Calls;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string State = "active";
        public HttpStatusCode CustomerWriteResult = HttpStatusCode.OK;
        public bool WrongOwner;
        public HttpStatusCode WriteResult = HttpStatusCode.Created;
        public bool SaveSubscription = true;

        private static object Product(string handle, string family = "membership", bool card = false, string? archived = null) =>
            new
            {
                handle, name = "Starter", price_in_cents = 1800, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived
            };

        private object Customer => new { id = 34, reference = _reference };

        private object Subscription => new
        {
            subscription = new
            {
                id = 49, customer = WrongOwner ? new { id = 56, reference = "other-customer" } : Customer,
                product = Product("starter"),
                state = State, currency = "CAD", product_price_in_cents = 1650, next_assessment_at = "2030-02-02T01:00:00Z"
            }
        };

        private static HttpResponseMessage Reply(object body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")),
                request.Headers.Authorization!.ToString());
            switch (request.RequestUri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Reply(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case "/prefix/product_families/handle:membership/products.json":
                    return Reply(new[]
                    {
                        Product("starter"), Product("card", card: true), Product("foreign", "other"),
                        Product("archived", archived: "2020-01-01T00:00:00Z")
                    }.Select(product => new { product }));
                case "/prefix/customers/lookup.json":
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Reply(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/customers/34/subscriptions.json":
                    return Reply(_enrolled ? new[] { Subscription } : Array.Empty<object>());
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("uniqueness_token").GetString()));
            if (request.RequestUri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var customer = body.GetProperty("customer");
                Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                return Reply(new { customer = Customer }, CustomerWriteResult);
            }

            Assert.AreEqual("/prefix/subscriptions.json", request.RequestUri.AbsolutePath);
            Interlocked.Increment(ref SubscriptionPosts);
            var enrollment = body.GetProperty("subscription");
            Assert.AreEqual(34, enrollment.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("starter", enrollment.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
            await Task.Delay(30, ct);
            _enrolled = SaveSubscription;
            return WriteResult == HttpStatusCode.Created ? Reply(Subscription, WriteResult)
                : Reply(new { errors = new[] { "sensitive upstream detail" } }, WriteResult);
        }
    }
}
