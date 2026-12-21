using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient AuthedClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    [DataTestMethod]
    [DataRow("/api/subscription-plans")]
    [DataRow("/api/my-subscriptions")]
    public async Task RequiresJwt(string url)
    {
        var response = await ProgramTest.NewClient.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresJwt()
    {
        var response = await ProgramTest.NewClient.PostAsync("/api/subscriptions",
            new StringContent("{\"planHandle\":\"x\"}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeWithoutPlanHandleIsBadRequest()
    {
        var response = await AuthedClient().PostAsync("/api/subscriptions",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnreachableMaxioIsMappedTo503NotRaw500()
    {
        // The test host points Maxio:BaseUrl at a closed local port.
        var response = await AuthedClient().GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.DoesNotMatch(body, new System.Text.RegularExpressions.Regex("MaxioAdvancedBilling|127\\.0\\.0\\.1"));
    }

    [TestMethod]
    public void ReferencesAreDeterministicAndDoNotLeakTheUserName()
    {
        var a = MaxioSubscriptionService.SubscriptionReference("Demo@X.com", "plan");
        Assert.AreEqual(a, MaxioSubscriptionService.SubscriptionReference(" demo@x.com", "plan"));
        Assert.AreNotEqual(a, MaxioSubscriptionService.SubscriptionReference("demo@x.com", "other"));
        StringAssert.DoesNotMatch(a, new System.Text.RegularExpressions.Regex("demo"));
    }

    [TestMethod]
    public void MissingCredentialsFailFast()
    {
        Assert.ThrowsException<System.InvalidOperationException>(() => new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" }.Validate());
        Assert.ThrowsException<System.InvalidOperationException>(() => new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }.Validate());
        Assert.ThrowsException<System.InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "https://{site}.x" }.Validate());
        new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }.Validate();
    }
}
