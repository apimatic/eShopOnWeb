using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Access rules of the billing routes. These requests are refused before any Maxio call is made.
/// </summary>
[TestClass]
public class BillingAccessTest
{
    private static HttpClient ClientWith(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/subscriptions/1")]
    [DataRow("POST", "api/subscriptions/1/pause")]
    [DataRow("POST", "api/subscriptions/1/resume")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    [DataRow("POST", "api/subscriptions/1/restart")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("GET", "api/subscriptions/1/usage?date=2026-01-01")]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task RejectsAnonymousCallers(string method, string route)
    {
        var response = await ClientWith(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), route) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffRoutesRefuseShoppers(string method, string route)
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .SendAsync(new HttpRequestMessage(new HttpMethod(method), route) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRejectsUnknownBrandBeforeCallingMaxio()
    {
        var response = await ClientWith(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"Gold\",\"price\":9.5,\"brand\":\"No Such Brand\"}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Unknown brand");
    }

    [TestMethod]
    public async Task UsageRejectsImpossibleDateBeforeCallingMaxio()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/subscriptions/1/usage?date=2026-02-30");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresPlanHandle()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json("{}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
