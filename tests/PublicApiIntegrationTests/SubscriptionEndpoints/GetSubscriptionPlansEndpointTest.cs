using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;


namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class GetSubscriptionPlansEndpointTest
{
    [TestMethod]
    public async Task ReturnsUnauthorizedGivenNoToken()
    {
        var client = ProgramTest.NewClient;
        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedGivenInvalidToken()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-valid-jwt");

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsSubscriptionPlansGivenUserToken()
    {
        MaxioLiveTestGate.Require();

        var token = ApiTokenHelper.GetNormalUserToken();
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(model.SubscriptionPlans);
        Assert.IsTrue(model.SubscriptionPlans.Count > 0, "The configured product family should offer at least one plan.");
        foreach (var plan in model.SubscriptionPlans)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(plan.Handle), "Plans must expose a stable handle.");
            Assert.IsTrue(plan.PriceInCents >= 0);
            Assert.IsFalse(string.IsNullOrWhiteSpace(plan.IntervalUnit));
        }
    }
}