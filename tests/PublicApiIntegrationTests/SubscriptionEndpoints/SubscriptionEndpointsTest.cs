using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string TestApiKey = "integration-test-key";
    private const string DemoUserReference = "eshop-buyer-demouser@microsoft.com";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private static readonly FakeMaxioHandler _maxio = new();
    private static WebApplicationFactory<Program> _application = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = CreateApplication(_maxio, new Dictionary<string, string?>());
    }

    [ClassCleanup]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void TestInitialize() => _maxio.Reset();

    /// <summary>Hosts PublicApi with its Maxio HTTP traffic routed to <paramref name="maxio"/>.</summary>
    private static WebApplicationFactory<Program> CreateApplication(FakeMaxioHandler maxio, Dictionary<string, string?> overrides)
    {
        // Explicit values for every Maxio setting keep the tests independent of the developer's user-secrets.
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = TestApiKey,
            ["Maxio:Subdomain"] = "ignored-because-base-url-is-set",
            ["Maxio:BaseUrl"] = "https://maxio.test",
            ["Maxio:Environment"] = "",
            ["Maxio:ProductFamilyHandle"] = FakeMaxioHandler.ProductFamilyHandle,
            ["Maxio:DefaultPlanHandle"] = "",
            ["Maxio:PaymentCollectionMethod"] = "remittance",
            ["Maxio:PlanCacheSeconds"] = "0"
        };
        foreach (var setting in overrides)
        {
            settings[setting.Key] = setting.Value;
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioBillingGateway.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
    }

    private static HttpClient ClientFor(string? token, WebApplicationFactory<Program>? application = null)
    {
        // HTTPS from the start: the bearer token would not survive the API's HTTP-to-HTTPS redirect.
        var client = (application ?? _application).CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), _json)!;

    // ErrorDetails is serialized with its declared (Pascal-case) property names.
    private static async Task<ErrorDetails> ReadErrorAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<ErrorDetails>(await response.Content.ReadAsStringAsync())!;

    [TestMethod]
    public async Task EveryEndpointRequiresBearerToken()
    {
        var client = ClientFor(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredProductFamilyCheapestFirst()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEqual(new[] { "needs-card", "basic-plan", "eshop-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(pro.RequiresPaymentMethod);
        Assert.IsTrue(model.Plans.Single(p => p.Handle == "needs-card").RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task CallsMaxioAtConfiguredBaseUrlWithConfiguredApiKey()
    {
        await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        var request = _maxio.Requests.Single();
        Assert.AreEqual("maxio.test", request.Host);
        Assert.AreEqual($"/product_families/handle:{FakeMaxioHandler.ProductFamilyHandle}/products.json?page=1&per_page=200", request.PathAndQuery);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(TestApiKey + ":x")), request.Authorization);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsThem()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<SubscribeResponse>(response);
        Assert.IsTrue(model.Created);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsTrue(model.Subscription.IsCurrent);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.IsNotNull(model.Subscription.NextBillingAt);
        Assert.IsTrue(model.Subscription.NextBillingAt > DateTimeOffset.UtcNow.AddDays(27));

        // The shopper is linked to exactly one Maxio customer through a reference derived from the token's identity.
        var customer = _maxio.Customers.Single();
        Assert.AreEqual(DemoUserReference, (string?)customer["reference"]);
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["email"]);
        Assert.IsFalse(string.IsNullOrWhiteSpace((string?)customer["first_name"]));
        Assert.IsFalse(string.IsNullOrWhiteSpace((string?)customer["last_name"]));

        var subscription = _maxio.Subscriptions.Single();
        Assert.AreEqual(model.Subscription.Id, (long)subscription["id"]!);
        Assert.AreEqual((long)customer["id"]!, (long)subscription["customer"]!["id"]!);
        Assert.AreEqual("remittance", (string?)subscription["payment_collection_method"]);
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsExistingSubscriptionWithoutCreatingAnything()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var first = await ReadAsync<SubscribeResponse>(await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" })));

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = await ReadAsync<SubscribeResponse>(response);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _maxio.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ConcurrentSubscribeRequestsCreateOneCustomerAndOneSubscription()
    {
        _maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(100);
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        var ids = new HashSet<long>();
        foreach (var response in responses)
        {
            ids.Add((await ReadAsync<SubscribeResponse>(response)).Subscription.Id);
        }

        Assert.AreEqual(1, ids.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsListsOnlyTheCallersSubscriptions()
    {
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var someoneElse = ClientFor(ApiTokenHelper.GetAdminUserToken());
        await shopper.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        await shopper.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));
        await someoneElse.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await shopper.GetAsync("api/my-subscriptions"));
        var theirs = await ReadAsync<ListMySubscriptionsResponse>(await someoneElse.GetAsync("api/my-subscriptions"));

        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, mine.Subscriptions.Select(s => s.PlanHandle).ToArray());
        Assert.AreEqual("basic-plan", theirs.Subscriptions.Single().PlanHandle);
        Assert.AreEqual(2, _maxio.Customers.Count);
        Assert.IsTrue(mine.Subscriptions.All(s => s.State == "active" && s.NextBillingAt is not null && s.Currency == "USD"));
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNoCustomerForShopperWhoNeverSubscribed()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await ReadAsync<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanReturnsNotFound()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(new { planHandle = "no-such-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(404, (await ReadErrorAsync(response)).StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task SubscribeWithoutPlanReturnsBadRequestWhenNoDefaultPlanIsConfigured()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", Body(new { }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", content: null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsync("api/subscriptions", new StringContent("{\"planHandle\":", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task SubscribeToPlanThatNeedsPaymentMethodReturnsUnprocessableEntity()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(new { planHandle = "needs-card" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsBadGatewayWhenMaxioIsFailing()
    {
        _maxio.FailWith = HttpStatusCode.InternalServerError;

        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(502, (await ReadErrorAsync(response)).StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutLeakingTheKeyWhenMaxioRejectsCredentials()
    {
        _maxio.FailWith = HttpStatusCode.Unauthorized;

        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(TestApiKey));
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenMaxioIsNotConfigured()
    {
        var maxio = new FakeMaxioHandler();
        using var application = CreateApplication(maxio, new Dictionary<string, string?> { ["Maxio:ApiKey"] = "", ["Maxio:BaseUrl"] = "", ["Maxio:Subdomain"] = "" });
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken(), application);

        var plans = await client.GetAsync("api/subscription-plans");
        var subscribe = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        var mine = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, subscribe.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, mine.StatusCode);
        StringAssert.Contains((await ReadErrorAsync(plans)).Message, "Maxio:ApiKey");
        Assert.AreEqual(0, maxio.Requests.Count);

        // The rest of the API is unaffected.
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }

    [TestMethod]
    public async Task SubscribeWithoutPlanUsesConfiguredDefaultPlan()
    {
        var maxio = new FakeMaxioHandler();
        using var application = CreateApplication(maxio, new Dictionary<string, string?> { ["Maxio:DefaultPlanHandle"] = "basic-plan" });

        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken(), application).PostAsync("api/subscriptions", content: null);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("basic-plan", (await ReadAsync<SubscribeResponse>(response)).Subscription.PlanHandle);
    }
}
