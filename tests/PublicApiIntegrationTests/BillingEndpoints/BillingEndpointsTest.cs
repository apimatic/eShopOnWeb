using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real Maxio sandbox configured through the "Maxio:" settings (user-secrets).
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
        var response = await Client(null).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var create = await client.PostAsync("/api/admin/plans", Json("{\"name\":\"x\",\"price\":1,\"brandId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, create.StatusCode);
        var date = await client.PutAsync("/api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2030-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("/api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "no-such-plan-handle");
    }

    [TestMethod]
    public async Task PlanForAnUnknownBrandIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("/api/admin/plans", Json("{\"name\":\"x\",\"price\":1.5,\"brandId\":99999}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SomeoneElsesSubscriptionIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
