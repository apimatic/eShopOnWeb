using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Access rules and request validation that are decided before any Maxio call is made.</summary>
[TestClass]
public class BillingAccessTest
{
    private static HttpRequestMessage Req(HttpMethod method, string url, string? token, string? json = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return req;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.SendAsync(Req(HttpMethod.Get, "api/plans", null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans", "{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":1}")]
    [DataRow("POST", "api/admin/plans/1/currency-prices", "{\"currency\":\"EUR\",\"price\":1}")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date", "{\"date\":\"2030-01-01\"}")]
    public async Task StaffRoutesRefuseShoppers(string method, string url, string json)
    {
        var response = await ProgramTest.NewClient.SendAsync(
            Req(new HttpMethod(method), url, ApiTokenHelper.GetNormalUserToken(), json));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var response = await ProgramTest.NewClient.SendAsync(
            Req(HttpMethod.Get, "api/subscriptions/1/usage?date=10-12-2026", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
