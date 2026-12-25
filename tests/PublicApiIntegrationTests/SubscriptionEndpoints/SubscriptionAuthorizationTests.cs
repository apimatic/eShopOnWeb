using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionAuthorizationTests
{
    [TestMethod]
    public async Task Subscription_endpoints_require_a_jwt_bearer_token()
    {
        var client = ProgramTest.NewClient;

        var plans = await client.GetAsync("/api/subscription-plans");
        var mySubscriptions = await client.GetAsync("/api/my-subscriptions");
        using var subscribeRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions")
        {
            Content = new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json")
        };
        var subscribe = await client.SendAsync(subscribeRequest);

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mySubscriptions.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribe.StatusCode);
    }

}
