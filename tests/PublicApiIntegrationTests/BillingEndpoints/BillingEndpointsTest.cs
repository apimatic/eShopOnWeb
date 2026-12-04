using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Access rules and input checks of the billing endpoints. These reach the Maxio sandbox only where a valid request passes validation.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static StringContent Json(string s) => new(s, Encoding.UTF8, "application/json");

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    [DataRow("GET", "api/plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/subscriptions/1")]
    [DataRow("POST", "api/subscriptions/1/pause")]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task RejectsAnonymousCallers(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffRoutesRejectShoppers(string method, string url)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanWithUnknownBrandIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"T\",\"monthlyPrice\":5,\"brand\":\"No Such Brand\"}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "unknown brand");
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=04-12-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ForeignOrMissingSubscriptionIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
