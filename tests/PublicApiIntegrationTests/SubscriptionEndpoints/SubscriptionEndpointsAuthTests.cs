using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Verifies that the subscription endpoints are JWT-protected. These tests
/// never reach the Maxio integration (the request is rejected before the
/// handler runs), so they are deterministic regardless of billing
/// configuration.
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
    public async Task Subscriptions_WithoutToken_ReturnsUnauthorized()
    {
        var client = ProgramTest.NewClient;

        var response = await client.PostAsync(
            "api/subscriptions",
            new StringContent("{}", Encoding.UTF8, "application/json"));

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