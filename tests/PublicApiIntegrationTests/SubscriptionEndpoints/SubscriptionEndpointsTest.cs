using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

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
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json)!;

    private async Task<SubscriptionDto> Subscribe(HttpClient client, string plan)
    {
        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = plan }));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Read<SubscriptionResponse>(response)).Subscription;
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var client = Client();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }))).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = await Read<ListSubscriptionPlansResponse>(response);

        CollectionAssert.AreEquivalent(new[] { "pro", "basic" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "pro").Price);
        Assert.IsFalse(model.IsPartial);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndActiveSubscriptionBilledByInvoice()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var subscription = await Subscribe(client, "pro");

        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.IsTrue(subscription.IsActive);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(1, _maxio.CustomerCreates);
        CollectionAssert.AreEqual(new[] { "remittance" }, _maxio.SentCollectionMethods);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(subscription.Id, mine.Subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubmitCreatesOneCustomerAndOneSubscription()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro")));
        var again = await Subscribe(client, "pro");

        Assert.AreEqual(1, results.Select(r => r.Id).Append(again.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task DroppedConnectionOnCreateIsSettledByReadingTheProvider()
    {
        _maxio.DropConnectionAfterNextCreate = true;
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var subscription = await Subscribe(client, "basic");
        var again = await Subscribe(client, "basic");

        Assert.AreEqual("basic", subscription.PlanHandle);
        Assert.AreEqual(subscription.Id, again.Id);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ProviderRejectionSurfacesAs422WithTheProviderMessage()
    {
        _maxio.RejectNextCreateWith = "Coupon code is invalid";
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(new { planHandle = "pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Coupon code is invalid");
        Assert.AreEqual(0, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task UnknownOrArchivedPlanIsRejectedBeforeAnyWrite()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        foreach (var plan in new[] { "nope", "old", "" })
        {
            var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = plan }));
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, plan);
        }
        Assert.AreEqual(0, _maxio.CustomerCreates);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanAndRepeatsAreSafe()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var subscription = await Subscribe(client, "pro");

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            client.PostAsync($"api/subscriptions/{subscription.Id}/switch", Body(new { planHandle = "basic" }))));

        foreach (var response in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var switched = (await Read<SubscriptionResponse>(response)).Subscription;
            Assert.AreEqual("basic", switched.PlanHandle);
            Assert.AreEqual(2900, switched.PriceInCents);
        }
        Assert.AreEqual(1, _maxio.SubscriptionUpdates);
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndRepeatsAreSafe()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var subscription = await Subscribe(client, "pro");

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            client.PostAsync($"api/subscriptions/{subscription.Id}/cancel", null)));

        foreach (var response in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var canceled = (await Read<SubscriptionResponse>(response)).Subscription;
            Assert.AreEqual("canceled", canceled.State);
            Assert.IsFalse(canceled.IsActive);
        }
        Assert.AreEqual(1, _maxio.SubscriptionCancels);

        var switchCanceled = await client.PostAsync($"api/subscriptions/{subscription.Id}/switch", Body(new { planHandle = "basic" }));
        Assert.AreEqual(HttpStatusCode.Conflict, switchCanceled.StatusCode);

        // A new subscribe after cancel enrolls the shopper again.
        var renewed = await Subscribe(client, "pro");
        Assert.AreNotEqual(subscription.Id, renewed.Id);
    }

    [TestMethod]
    public async Task ShopperCannotTouchAnotherCustomersSubscription()
    {
        var foreignId = _maxio.SeedForeignSubscription();
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        await Subscribe(client, "basic"); // the caller has a customer, but not this subscription

        var cancel = await client.PostAsync($"api/subscriptions/{foreignId}/cancel", null);
        var change = await client.PostAsync($"api/subscriptions/{foreignId}/switch", Body(new { planHandle = "basic" }));

        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionCancels);
        Assert.AreEqual(0, _maxio.SubscriptionUpdates);
    }

    [TestMethod]
    public async Task NewShopperHasNoSubscriptions()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await Read<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerCreates); // reading never creates a customer
    }

    [TestMethod]
    public async Task ProviderCredentialFailureIsNotReportedAsTheCallersFault()
    {
        _maxio.FailEverythingWith = HttpStatusCode.Unauthorized;
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("MaxioAdvancedBilling"), "SDK type names must not leak to callers");
    }
}
