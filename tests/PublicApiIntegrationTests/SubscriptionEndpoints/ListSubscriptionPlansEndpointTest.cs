using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ListSubscriptionPlansEndpointTest
{
    [TestMethod]
    public async Task ReturnsAvailablePlans()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await client.GetAsync("/api/subscription-plans");

            response.EnsureSuccessStatusCode();
            var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

            Assert.IsNotNull(model);
            Assert.AreEqual(2, model.SubscriptionPlans.Count);

            var proPlan = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
            Assert.AreEqual("Pro Plan", proPlan.Name);
            Assert.AreEqual(29900, proPlan.PriceInCents);
            Assert.AreEqual(299.0m, proPlan.Price);
            Assert.AreEqual(1, proPlan.Interval);
            Assert.AreEqual("month", proPlan.IntervalUnit);
            Assert.AreEqual("eshop-subscribe", proPlan.ProductFamilyHandle);

            var basicPlan = model.SubscriptionPlans.Single(p => p.Handle == "basic-plan");
            Assert.AreEqual(2900, basicPlan.PriceInCents);
        }
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = factory.CreateClient();

            var response = await client.GetAsync("/api/subscription-plans");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}