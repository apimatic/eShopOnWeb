using System.Net;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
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
        var response = await client.SendAsync(new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void OptionsValidation_NamesMissingKeysNotValues()
    {
        var ok = MaxioOptions.IsValid(new MaxioOptions { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = null, BaseUrl = "nope" }, out var error);
        Assert.IsFalse(ok);
        StringAssert.Contains(error, "Maxio:ApiKey");
        StringAssert.Contains(error, "Maxio:ProductFamilyHandle");
        StringAssert.Contains(error, "Maxio:BaseUrl");
        Assert.IsFalse(error.Contains("Subdomain"));
    }

    [TestMethod]
    public void OptionsValidation_AcceptsCompleteConfigAndOptionalBaseUrl()
    {
        Assert.IsTrue(MaxioOptions.IsValid(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }, out _));
        Assert.IsTrue(MaxioOptions.IsValid(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "https://x.example" }, out _));
    }
}
