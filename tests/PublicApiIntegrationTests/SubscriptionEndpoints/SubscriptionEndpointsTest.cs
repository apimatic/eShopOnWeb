using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Runs against the real Maxio sandbox configured through the Maxio: settings (no stubbing).</summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlans()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWithReason()
    {
        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "Brandless", monthlyPrice = 1, brand = "No such brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Unknown brand");
    }

    [TestMethod]
    public async Task UnknownSubscriptionIs404()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsValidDate()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1/usage?date=nope");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
