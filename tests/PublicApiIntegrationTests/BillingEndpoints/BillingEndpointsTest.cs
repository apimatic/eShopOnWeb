using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run the real app against the Maxio sandbox (Maxio:* from user-secrets); Maxio is not stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansNeedASignedInUser()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlans()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        response.EnsureSuccessStatusCode();
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"complete\":true");
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = await client.PostAsync("/api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, created.StatusCode);
        var date = await client.PutAsync("/api/admin/subscriptions/1/next-billing-date", Json("{\"nextBillingDate\":\"2030-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAPlanTheShopDoesNotOfferIsRefusedWithAReason()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("/api/subscriptions", Json("{\"planHandle\":\"no-such-plan\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task StaffCannotAddAPlanToAnUnknownBrand()
    {
        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("/api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":9999}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
