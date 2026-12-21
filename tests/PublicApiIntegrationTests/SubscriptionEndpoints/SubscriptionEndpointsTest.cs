using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
    public async Task RequireAuthentication(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MaxioOutageIsReportedAs5xxNotAsEmptyData()
    {
        // BaseUrl in appsettings.test.json points at a closed port: the failure must surface, not be swallowed.
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [TestMethod]
    public void SettingsValidationNamesTheMissingKey()
    {
        Assert.AreEqual("Maxio:ApiKey is not configured.",
            MaxioSettings.Validate(new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.AreEqual("Maxio:ProductFamilyHandle is not configured.",
            MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", Subdomain = "s" }));
        StringAssert.Contains(
            MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }), "Maxio:Subdomain");
        Assert.IsNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1" }));
        Assert.IsNotNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s", PaymentCollectionMethod = "bogus" }));
    }
}
