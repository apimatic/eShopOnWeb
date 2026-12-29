using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequireAuthentication(string method, string route)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), route)
        {
            Content = method == "POST" ? new StringContent("{}", System.Text.Encoding.UTF8, "application/json") : null
        });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SettingsReportEveryMissingKey()
    {
        var settings = new MaxioSettings { ApiKey = " ", Subdomain = "s" };
        CollectionAssert.AreEquivalent(new[] { "Maxio:ApiKey", "Maxio:ProductFamilyHandle" }, new System.Collections.Generic.List<string>(settings.MissingKeys()));
    }

    [TestMethod]
    public void BaseUrlIsOptional()
    {
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };
        Assert.AreEqual(0, settings.MissingKeys().Count);
    }
}
