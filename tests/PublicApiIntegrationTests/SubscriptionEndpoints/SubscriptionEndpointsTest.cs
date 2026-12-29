using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequireJwt(string method, string route)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void OptionsRejectMissingValues()
    {
        var results = new MaxioOptions { ApiKey = " ", Subdomain = null, ProductFamilyHandle = "f", BaseUrl = "not a url" }
            .Validate(new System.ComponentModel.DataAnnotations.ValidationContext(new object())).ToList();
        Assert.AreEqual(3, results.Count);
    }

    [TestMethod]
    public void OptionsAcceptCompleteValues()
    {
        var results = new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }
            .Validate(new System.ComponentModel.DataAnnotations.ValidationContext(new object())).ToList();
        Assert.AreEqual(0, results.Count);
    }
}
