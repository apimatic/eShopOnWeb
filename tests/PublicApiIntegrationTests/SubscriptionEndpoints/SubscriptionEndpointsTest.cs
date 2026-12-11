using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoUser = "demouser@microsoft.com";

    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _maxio = new FakeMaxio();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient Client(string? token = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Subscribe(string planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var anonymous = _factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("api/subscriptions", Subscribe("eshop-pro"))).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsLivePlansOfTheConfiguredFamily()
    {
        var response = await Client().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
        Assert.IsTrue(model.IsComplete);
        Assert.AreEqual("test-family", model.ProductFamilyHandle);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "eshop-pro").Price);
        Assert.AreEqual("/product_families/handle:test-family/products.json", Uri.UnescapeDataString(_maxio.Requests.Single().Path));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionKeyedOnTheUser()
    {
        var response = await Client().PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(model.Created);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.IsNotNull(model.Subscription.NextBillingAt);

        var customerKey = MaxioSubscriptionBillingService.CustomerKey(DemoUser);
        var subscriptionKey = MaxioSubscriptionBillingService.SubscriptionKey(DemoUser, "eshop-pro");
        Assert.IsTrue(_maxio.Customers.ContainsKey(customerKey));
        Assert.IsTrue(_maxio.Subscriptions.ContainsKey(subscriptionKey));

        var customerBody = _maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/customers.json").Body!;
        StringAssert.Contains(customerBody, $"\"reference\":\"{customerKey}\"");
        StringAssert.Contains(customerBody, $"\"email\":\"{DemoUser}\"");
        var subscriptionBody = _maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!;
        StringAssert.Contains(subscriptionBody, $"\"reference\":\"{subscriptionKey}\"");
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task StatementBasedSiteGetsInvoiceCollection()
    {
        _maxio.RelationshipInvoicing = false;

        var response = await Client().PostAsync("api/subscriptions", Subscribe("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscriptionBody = _maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!;
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSubscribesConvergeOnOneSubscription()
    {
        var client = Client();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsync("api/subscriptions", Subscribe("eshop-pro"))));
        var again = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(",", responses.Select(r => (int)r.StatusCode)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var ids = await Task.WhenAll(responses.Append(again).Select(async r =>
            (await r.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription.Id));
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ExistingSubscriptionIsReturnedWithoutWriting()
    {
        _maxio.SeedSubscription(MaxioSubscriptionBillingService.CustomerKey(DemoUser),
            MaxioSubscriptionBillingService.SubscriptionKey(DemoUser, "basic-plan"), "basic-plan");

        var response = await Client().PostAsync("api/subscriptions", Subscribe("basic-plan"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Created);
        Assert.AreEqual(0, _maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(0, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task DroppedWriteIsSettledByReFindingTheKey()
    {
        _maxio.DropNextSubscriptionResponse = true;

        var response = await Client().PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json")); // never resent
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UnknownOrArchivedPlanIsRefusedBeforeAnyWrite()
    {
        var client = Client();

        var unknown = await client.PostAsync("api/subscriptions", Subscribe("no-such-plan"));
        var archived = await client.PostAsync("api/subscriptions", Subscribe("old-plan"));
        var missing = await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.IsFalse(_maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ProviderValidationErrorIsSurfacedAs422WithoutLeakingInternals()
    {
        _maxio.RejectSubscriptionsWith = new[] { "No payment method was on file for the $299.00 balance" };

        var response = await Client().PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "No payment method was on file");
        Assert.IsFalse(body.Contains("maxio.invalid", StringComparison.OrdinalIgnoreCase), body);
        Assert.IsFalse(body.Contains("MaxioAdvancedBilling", StringComparison.Ordinal), body);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewShopperAndCreatesNothing()
    {
        var response = await Client().GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!.Subscriptions.Count);
        Assert.IsFalse(_maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task MySubscriptionsListsOnlyTheCallersSubscriptions()
    {
        _maxio.SeedSubscription(MaxioSubscriptionBillingService.CustomerKey(DemoUser),
            MaxioSubscriptionBillingService.SubscriptionKey(DemoUser, "eshop-pro"), "eshop-pro");
        _maxio.SeedSubscription(MaxioSubscriptionBillingService.CustomerKey("admin@microsoft.com"),
            MaxioSubscriptionBillingService.SubscriptionKey("admin@microsoft.com", "basic-plan"), "basic-plan");

        var response = await Client().GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual("eshop-pro", model.Subscriptions.Single().PlanHandle);
    }
}
