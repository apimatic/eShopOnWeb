using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MySubscriptionListEndpointTest
{
    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsNothingAndCreatesNoCustomerForAShopperWhoNeverSubscribed()
    {
        using var api = new SubscriptionApiFactory();

        var subscriptions = await ListSubscriptions(api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()));

        Assert.AreEqual(0, subscriptions.Subscriptions.Count);
        Assert.AreEqual(0, api.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReflectsASubscriptionRightAfterSubscribing()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = await Subscribe(client, "basic");

        var subscriptions = await ListSubscriptions(client);

        var subscription = subscriptions.Subscriptions.Single();
        Assert.AreEqual(created.Subscription.Id, subscription.Id);
        Assert.AreEqual("basic", subscription.PlanHandle);
        Assert.AreEqual(29.00m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(created.Subscription.NextBillingDate, subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task ReturnsOnlyTheCallersSubscriptions()
    {
        using var api = new SubscriptionApiFactory();
        var shopper = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var admin = api.CreateClientFor(ApiTokenHelper.GetAdminUserToken());
        await Subscribe(shopper, "basic");
        await Subscribe(shopper, "pro");
        await Subscribe(admin, "pro");

        var shoppers = await ListSubscriptions(shopper);
        var admins = await ListSubscriptions(admin);

        CollectionAssert.AreEquivalent(new[] { "basic", "pro" }, shoppers.Subscriptions.Select(s => s.PlanHandle).ToArray());
        CollectionAssert.AreEqual(new[] { "pro" }, admins.Subscriptions.Select(s => s.PlanHandle).ToArray());
    }

    [TestMethod]
    public async Task KeepsShowingEndedSubscriptionsMarkedAsNotCurrent()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = await Subscribe(client, "pro");
        api.Maxio.Cancel(created.Subscription.Id);

        var subscriptions = await ListSubscriptions(client);

        var subscription = subscriptions.Subscriptions.Single();
        Assert.AreEqual("canceled", subscription.State);
        Assert.IsFalse(subscription.IsCurrent);
    }

    private static async Task<ListMySubscriptionsResponse> ListSubscriptions(HttpClient client)
    {
        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
    }

    private static async Task<CreateSubscriptionResponse> Subscribe(HttpClient client, string planHandle)
    {
        var body = new StringContent($$"""{"planHandle":"{{planHandle}}"}""", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
    }
}
