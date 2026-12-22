using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionPlanEndpoints;

[TestClass]
public class ListSubscriptionPlansEndpointTest
{
    private static readonly FakeSubscriptionBillingService Fake = new();
    private static WebApplicationFactory<Program>? _factory;

    [TestInitialize]
    public void Initialize()
    {
        Fake.Reset();
        _factory ??= SubscriptionTestHost.CreateFactory(Fake);
    }

    private static HttpClient CreateAuthorizedClient()
        => SubscriptionTestHost.CreateClient(_factory!, ApiTokenHelper.GetNormalUserToken());

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var client = SubscriptionTestHost.CreateClient(_factory!);

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsPlansWithToken()
    {
        var client = CreateAuthorizedClient();

        var response = await client.GetAsync("/api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model!.SubscriptionPlans.Count);

        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task ReturnsServerErrorWithErrorsWhenMaxioIsMisconfigured()
    {
        Fake.PlansException = new MaxioConfigurationException(
            "Maxio billing is not configured: 'Maxio:ProductFamilyHandle' is missing.");

        var client = CreateAuthorizedClient();

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ErrorResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(1, model!.Errors.Count);
        StringAssert.Contains(model.Errors[0], "ProductFamilyHandle");
    }
}