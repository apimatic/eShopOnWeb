using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real app and the Maxio sandbox configured through user-secrets (Maxio:* keys); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ClientFor(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefusedWith404()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle-xyz\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageWithABadDateIsRefusedWith400()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=10-12-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForShoppers()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brand\":\"Azure\"}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans/1/currency-prices", Json("{\"currency\":\"EUR\",\"price\":1}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2030-01-01\"}"))).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanWithABrandOutsideTheCatalogIsRefusedWith422()
    {
        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"Plan nobrand\",\"monthlyPrice\":1,\"brand\":\"Not A Brand\"}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }
}
