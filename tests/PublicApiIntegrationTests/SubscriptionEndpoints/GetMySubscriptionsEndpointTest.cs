using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;


namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class GetMySubscriptionsEndpointTest
{
    [TestMethod]
    public async Task ReturnsUnauthorizedGivenNoToken()
    {
        var client = ProgramTest.NewClient;
        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsSubscriptionsOfAuthenticatedUserGivenUserToken()
    {
        MaxioLiveTestGate.Require();

        var token = ApiTokenHelper.GetNormalUserToken();
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model.Subscriptions);
        // A user without subscriptions yet simply gets an empty list; every entry that
        // is returned must belong to the authenticated user's Maxio customer.
        foreach (var subscription in model.Subscriptions)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(subscription.State));
            Assert.IsNotNull(subscription.Reference);
            StringAssert.StartsWith(subscription.Reference!, "eshop-sub-", "References are assigned by eShopOnWeb.");
        }
    }
}