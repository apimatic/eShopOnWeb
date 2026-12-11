using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the Maxio sandbox configured through the Maxio: settings (user-secrets).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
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
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "plans");
    }

    [TestMethod]
    public async Task AdminRoutesAreForbiddenForShoppers()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brand\":\".NET\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, created.StatusCode);
        var currency = await client.PostAsync("api/admin/plans/1/currency-prices", Json("{\"currency\":\"EUR\",\"price\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, currency.StatusCode);
        var billing = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"nextBillingDate\":\"2099-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRejectedWithReason()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brand\":\"No such brand\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Unknown brand");
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRejected()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageRequiresValidDate()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ForeignSubscriptionIsNotFound()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
