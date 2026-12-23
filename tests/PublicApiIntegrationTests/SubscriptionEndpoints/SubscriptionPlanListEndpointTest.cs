using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionPlanListEndpointTest
{
    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Calls.Count);
    }

    [TestMethod]
    public async Task ReturnsThePlansOfTheConfiguredProductFamilyCheapestFirst()
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        CollectionAssert.AreEqual(new[] { "basic", "pro" }, model!.SubscriptionPlans.Select(p => p.Handle).ToArray());

        var pro = model.SubscriptionPlans[1];
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenBillingIsNotConfigured()
    {
        using var api = new SubscriptionApiFactory { BillingConfigured = false };

        var response = await api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Calls.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithRetryAfterWhenMaxioIsDown()
    {
        using var api = new SubscriptionApiFactory();
        api.Maxio.Outage = HttpStatusCode.BadGateway;

        var response = await api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
    }

    [TestMethod]
    public async Task LeavesTheRestOfTheApiWorkingWhenBillingIsNotConfigured()
    {
        using var api = new SubscriptionApiFactory { BillingConfigured = false };

        var response = await api.CreateClient().GetAsync("api/catalog-brands");

        response.EnsureSuccessStatusCode();
    }
}
