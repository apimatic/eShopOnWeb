using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointAuthTests
{
    [DataTestMethod]
    [DataRow("GET", "/api/subscription-plans")]
    [DataRow("POST", "/api/subscriptions")]
    [DataRow("GET", "/api/my-subscriptions")]
    public async Task SubscriptionEndpointsRequireBearerAuthentication(string method, string path)
    {
        using var client = ProgramTest.NewClient;
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
