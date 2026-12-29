using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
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
    public async Task RequiresJwt(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SettingsValidation()
    {
        Assert.IsNotNull(MaxioSettings.Validate(new MaxioSettings()));
        Assert.IsNotNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }));
        Assert.IsNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }));
        Assert.IsNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://x.example" }));
        Assert.IsNotNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "nope" }));
    }
}
