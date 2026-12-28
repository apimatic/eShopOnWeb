using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequireJwt(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SettingsValidation_NamesMissingKeysOnly()
    {
        var problems = MaxioSettings.Validate(new MaxioSettings());
        Assert.AreEqual(3, problems.Length);
        Assert.IsTrue(problems.All(p => p.Contains("Maxio:")));

        Assert.AreEqual(0, MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Length);
        // BaseUrl replaces the need for a subdomain, but must be absolute http(s).
        Assert.AreEqual(0, MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1" }).Length);
        Assert.AreEqual(1, MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "nope" }).Length);
    }

    [TestMethod]
    public async Task KeyedLock_SerialisesSameKeyAndReleases()
    {
        var gate = new KeyedLock();
        var first = await gate.AcquireAsync("u", CancellationToken.None);
        var second = gate.AcquireAsync("u", CancellationToken.None);
        await Task.Delay(100);
        Assert.IsFalse(second.IsCompleted);
        using var other = await gate.AcquireAsync("v", CancellationToken.None); // different key is independent
        first.Dispose();
        (await second).Dispose();
    }
}
