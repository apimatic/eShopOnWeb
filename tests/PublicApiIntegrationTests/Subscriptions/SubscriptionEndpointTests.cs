using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task SubscriptionEndpointsRequireBearerToken()
    {
        var client = ProgramTest.NewClient;

        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""))).StatusCode);
    }

    [TestMethod]
    public async Task MissingPlanHandleIsRejected()
    {
        var client = ProgramTest.NewClient;
        // Obtain the token through the real authenticate endpoint; the WebApplicationFactory
        // host seeds the same Identity users used by the running API.
        var auth = await client.PostAsync("api/authenticate", Json(
            $$"""{"username":"demouser@microsoft.com","password":"{{Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.DEFAULT_PASSWORD}}"}"""));
        auth.EnsureSuccessStatusCode();
        using var authJson = JsonDocument.Parse(await auth.Content.ReadAsStringAsync());
        var token = authJson.RootElement.GetProperty("token").GetString();

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/subscriptions") { Content = Json("{}") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
