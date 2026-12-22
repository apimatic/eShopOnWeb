using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The subscription endpoints are part of the authenticated surface of the API: every one of
/// them must reject unauthenticated callers before any Maxio call is made.
/// </summary>
[TestClass]
public class SubscriptionEndpointAuthTests
{
    [TestMethod]
    public async Task SubscriptionPlans_WithoutToken_ReturnsUnauthorized()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_WithoutToken_ReturnsUnauthorized()
    {
        var content = new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json");

        var response = await ProgramTest.NewClient.PostAsync("/api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_WithoutToken_ReturnsUnauthorized()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_WithGarbageToken_ReturnsUnauthorized()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/subscription-plans");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-jwt");

        var response = await ProgramTest.NewClient.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}