using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Checks the billing endpoints' own rules (authentication, role, input validation). These requests are
/// refused before anything is sent to Maxio; the Maxio-backed flows were exercised against the sandbox.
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
    public async Task PlansRequireAToken()
    {
        var response = await ClientFor(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionRoutesRequireAToken()
    {
        var response = await ClientFor(null).PostAsync("api/subscriptions", Json("{\"planHandle\":\"x\"}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseAShopper()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans/1/currency-prices", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsAPositivePrice()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"X\",\"monthlyPrice\":0,\"brandId\":1}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsABrandInTheCatalog()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"X\",\"monthlyPrice\":5,\"brandId\":99999}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateMustBeInTheFuture()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2001-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=12/03/2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
