using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionEndpointAuthorizationTests
{
    [TestMethod]
    public async Task SubscriptionEndpoints_RejectAnonymousCallers()
    {
        using var client = ProgramTest.NewClient;

        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.GetAsync("api/my-subscriptions")).StatusCode);

        var body = new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsync("api/subscriptions", body)).StatusCode);
    }
}
