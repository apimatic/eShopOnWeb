using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// e.g. user-secrets); Maxio is never stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task SubscribingToAnUnlistedPlanIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json("{\"planHandle\":\"not-a-plan-xyz\"}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }

    [TestMethod]
    public async Task UnknownSubscriptionIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans/1/currency-prices", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task StaffPlanWithUnknownBrandIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/admin/plans", Json("{\"name\":\"X\",\"monthlyPrice\":5,\"brandId\":9999}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsARealDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=2026-13-45");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
