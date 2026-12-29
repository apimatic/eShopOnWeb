using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("GET", "api/subscription-plans")]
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
    public void OptionsValidation_NamesMissingKeysWithoutValues()
    {
        var options = new MaxioOptions { ApiKey = "secret-value", Subdomain = " " };
        var ex = Assert.ThrowsException<InvalidOperationException>(options.Validate);
        StringAssert.Contains(ex.Message, "Maxio:Subdomain");
        StringAssert.Contains(ex.Message, "Maxio:ProductFamilyHandle");
        Assert.IsFalse(ex.Message.Contains("secret-value"));
    }
}
