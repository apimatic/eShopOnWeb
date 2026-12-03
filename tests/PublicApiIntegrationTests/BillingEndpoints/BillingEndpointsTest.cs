using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests run against the real Maxio sandbox configured through the Maxio: settings
/// (user-secrets); the ones below only exercise rules that are decided before a write.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSeesPlansFromTheSandbox()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "plans");
    }

    [TestMethod]
    public async Task ShopperCannotAddPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"price\":5,\"brand\":\"Azure\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanWithUnknownBrandIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"price\":5,\"brand\":\"No such brand\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not a catalog brand");
    }

    [TestMethod]
    public async Task UsageNeedsADate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateRefusesThePast()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2001-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
