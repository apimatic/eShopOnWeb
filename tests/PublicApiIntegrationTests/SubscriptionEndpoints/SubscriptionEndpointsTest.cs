using System.Net;
using System.Net.Http;
using System.Text;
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
    public async Task RequireJwt(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await ProgramTest.NewClient.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

[TestClass]
public class MaxioSettingsValidatorTest
{
    private static bool Ok(MaxioSettings s) => new MaxioSettingsValidator().Validate(null, s).Succeeded;

    [TestMethod]
    public void RejectsMissingOrBlankValues()
    {
        Assert.IsFalse(Ok(new MaxioSettings()));
        Assert.IsFalse(Ok(new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.IsFalse(Ok(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "" }));
        Assert.IsFalse(Ok(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }));
    }

    [TestMethod]
    public void AcceptsCompleteSettingsWithOrWithoutBaseUrl()
    {
        Assert.IsTrue(Ok(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.IsTrue(Ok(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1234" }));
    }
}
