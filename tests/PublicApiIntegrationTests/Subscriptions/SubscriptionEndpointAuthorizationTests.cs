using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public sealed class SubscriptionEndpointAuthorizationTests
{
    [TestMethod]
    public async Task SubscriptionRoutesRequireJwtAuthentication()
    {
        using HttpClient client = ProgramTest.NewClient;

        using HttpResponseMessage plans = await client.GetAsync("api/subscription-plans");
        using HttpResponseMessage subscriptions = await client.GetAsync("api/my-subscriptions");
        using var request = new StringContent(
            "{\"planHandle\":\"eshop-pro\",\"firstName\":\"Test\",\"lastName\":\"Shopper\"}",
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage create = await client.PostAsync("api/subscriptions", request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscriptions.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, create.StatusCode);
    }
}
