using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Verifies the Maxio subscription endpoints are JWT-protected. These tests are
/// hermetic: they never reach the Maxio API (unauthenticated requests are
/// rejected before any handler runs).
/// </summary>
[TestClass]
public class SubscriptionEndpointAuthTest
{
    [TestMethod]
    public async Task SubscriptionPlans_RequiresAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_RequiresAuthentication()
    {
        var response = await ProgramTest.NewClient.PostAsync("api/subscriptions",
            new StringContent("""{"productHandle":"eshop-pro"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_RequiresAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}