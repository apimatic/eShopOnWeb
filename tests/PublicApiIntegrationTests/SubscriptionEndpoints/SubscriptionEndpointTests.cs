using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequiresJwt(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void OptionsValidatorRejectsMissingSettings()
    {
        var validator = new MaxioOptionsValidator();
        Assert.IsTrue(validator.Validate(null, new MaxioOptions()).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioOptions { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Succeeded);
    }
}
