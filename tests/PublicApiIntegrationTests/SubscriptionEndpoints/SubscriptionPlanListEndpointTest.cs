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
        using var factory = new SubscriptionApiFactory();

        var response = await factory.CreateAnonymousClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReturnsTheActivePlansOfTheConfiguredProductFamily()
    {
        using var factory = new SubscriptionApiFactory { ConfigureMaxio = o => o.DefaultPlanHandle = "eshop-pro" };
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
        CollectionAssert.AreEqual(new[] { "card-only", "basic-plan", "eshop-pro" }, model.SubscriptionPlans.Select(p => p.Handle).ToArray());

        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsTrue(pro.IsDefault);
        Assert.IsFalse(pro.RequiresPaymentMethod);
        Assert.IsTrue(model.SubscriptionPlans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
        CollectionAssert.Contains(factory.Maxio.Requests, $"GET /product_families/handle:{FakeMaxioApi.ProductFamilyHandle}/products.json");
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenMaxioIsDown()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.FailWith = HttpStatusCode.BadGateway;
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableNamingTheMissingSettingsWhenNotConfigured()
    {
        using var factory = new SubscriptionApiFactory
        {
            ConfigureMaxio = o =>
            {
                o.ApiKey = null;
                o.ProductFamilyHandle = null;
            }
        };
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "Maxio:ApiKey");
        StringAssert.Contains(body, "Maxio:ProductFamilyHandle");
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenTheProductFamilyDoesNotExist()
    {
        using var factory = new SubscriptionApiFactory { ConfigureMaxio = o => o.ProductFamilyHandle = "no-such-family" };
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutEchoingTheKeyWhenMaxioRejectsIt()
    {
        using var factory = new SubscriptionApiFactory { ConfigureMaxio = o => o.ApiKey = "wrong-key-value" };
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("wrong-key-value"));
    }
}
