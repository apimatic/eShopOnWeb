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
    private static StringContent Plan(string planHandle)
    {
        return new StringContent($$"""{"planHandle":"{{planHandle}}"}""", Encoding.UTF8, "application/json");
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        using var factory = new SubscriptionApiFactory();

        var response = await factory.CreateAnonymousClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsAnEmptyListAndCreatesNothingForAShopperWhoNeverSubscribed()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, factory.Maxio.Customers.Count);
        Assert.IsFalse(factory.Maxio.Requests.Any(r => r.StartsWith("POST")));
    }

    [TestMethod]
    public async Task ReturnsOnlyTheCallersSubscriptions()
    {
        using var factory = new SubscriptionApiFactory();
        var demo = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var admin = factory.CreateClientFor(ApiTokenHelper.GetAdminUserToken());
        await demo.PostAsync("api/subscriptions", Plan("basic-plan"));
        await demo.PostAsync("api/subscriptions", Plan("eshop-pro"));
        await admin.PostAsync("api/subscriptions", Plan("eshop-pro"));

        var response = await demo.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, model.Subscriptions.Select(s => s.PlanHandle).ToArray());
        Assert.IsTrue(model.Subscriptions.All(s => s.State == "active" && s.NextBillingAt is not null && s.Price > 0));

        var adminModel = (await (await admin.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, adminModel.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenMaxioIsDown()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.FailWith = HttpStatusCode.InternalServerError;
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
