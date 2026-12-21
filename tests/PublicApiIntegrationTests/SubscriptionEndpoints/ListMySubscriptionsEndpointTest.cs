using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ListMySubscriptionsEndpointTest
{
    [TestMethod]
    public async Task ReturnsEmptyListWhenCallerHasNeverSubscribed()
    {
        var (factory, fake) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await client.GetAsync("/api/my-subscriptions");

            response.EnsureSuccessStatusCode();
            var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

            Assert.IsNotNull(model);
            Assert.AreEqual(0, model.Subscriptions.Count);
            Assert.AreEqual(0, fake.CustomerCount); // GET must not create a billing customer
        }
    }

    [TestMethod]
    public async Task ReturnsSubscriptionsAfterSubscribing()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var subscribe = await client.PostAsync("/api/subscriptions",
                new StringContent(new { productHandle = "eshop-pro" }.ToJson(), Encoding.UTF8, "application/json"));
            subscribe.EnsureSuccessStatusCode();

            var response = await client.GetAsync("/api/my-subscriptions");

            response.EnsureSuccessStatusCode();
            var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

            Assert.IsNotNull(model);
            Assert.AreEqual(1, model.Subscriptions.Count);

            var subscription = model.Subscriptions[0];
            Assert.AreEqual("eshop-pro", subscription.PlanHandle);
            Assert.AreEqual("Pro Plan", subscription.PlanName);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(29900, subscription.PlanPriceInCents);
            Assert.IsNotNull(subscription.NextBillingAt);
            Assert.IsNotNull(subscription.CreatedAt);
        }
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = factory.CreateClient();

            var response = await client.GetAsync("/api/my-subscriptions");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}