using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public sealed class SubscriptionEndpointsAuthenticationTest
{
    [TestMethod]
    public async Task SubscriptionRoutesRejectRequestsWithoutBearerToken()
    {
        var plansResponse = await ProgramTest.NewClient.GetAsync("api/subscription-plans");
        var mySubscriptionsResponse = await ProgramTest.NewClient.GetAsync("api/my-subscriptions");
        var subscribeResponse = await ProgramTest.NewClient.PostAsync(
            "api/subscriptions",
            new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, plansResponse.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mySubscriptionsResponse.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribeResponse.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionRoutesAcceptTokensIssuedByThePublicApiAuthenticateEndpoint()
    {
        var client = ProgramTest.NewClient;
        var token = await ApiTokenHelper.GetNormalUserTokenAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.PostAsync(
            "api/subscriptions",
            new StringContent("{\"planHandle\":\"\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
