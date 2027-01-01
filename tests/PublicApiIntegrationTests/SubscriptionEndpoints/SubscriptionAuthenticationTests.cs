using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionAuthenticationTests
{
    [DataTestMethod]
    [DataRow("GET", "/api/subscription-plans")]
    [DataRow("POST", "/api/subscriptions")]
    [DataRow("GET", "/api/my-subscriptions")]
    public async Task SubscriptionRoutesRequireJwt(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = new StringContent("{\"planHandle\":\"sample\"}", Encoding.UTF8, "application/json");
        }

        using var response = await ProgramTest.NewClient.SendAsync(request);

        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, responseBody);
    }
}
