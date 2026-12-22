using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Verifies that the Maxio subscription endpoints are registered and JWT-protected.
/// These tests never reach Maxio: unauthenticated requests are rejected before the
/// billing service is invoked.
/// </summary>
[TestClass]
public class SubscriptionEndpointsAuthTests
{
    [TestMethod]
    public async Task SubscriptionPlans_WithoutToken_ReturnsUnauthorized()
    {
        var client = ProgramTest.NewClient;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_WithoutToken_ReturnsUnauthorized()
    {
        var client = ProgramTest.NewClient;
        var content = new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json");

        var response = await client.PostAsync("api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_WithoutToken_ReturnsUnauthorized()
    {
        var client = ProgramTest.NewClient;

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_WithInvalidToken_ReturnsUnauthorized()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-valid-jwt");

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}