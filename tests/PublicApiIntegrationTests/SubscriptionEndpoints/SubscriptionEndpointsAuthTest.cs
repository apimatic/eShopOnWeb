using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsAuthTest
{
    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task AllSubscriptionEndpointsRequireAJwt()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions", Json("{\"planHandle\":\"x\"}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions/1/switch", Json("{\"planHandle\":\"x\"}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions/1/cancel", null)).StatusCode);
    }

    [TestMethod]
    public void SettingsRequireEveryCredentialPart()
    {
        var ok = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };
        ok.Validate();

        foreach (var broken in new[]
        {
            new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" },
            new MaxioSettings { ApiKey = "k", Subdomain = null, ProductFamilyHandle = "f" },
            new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "" },
            new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" },
        })
        {
            Assert.ThrowsException<InvalidOperationException>(broken.Validate);
        }
    }
}
