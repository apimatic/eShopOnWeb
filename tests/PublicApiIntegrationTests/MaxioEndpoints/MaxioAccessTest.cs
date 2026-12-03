using Microsoft.eShopWeb;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.MaxioEndpoints;

/// <summary>Who may call the billing routes. These never reach Maxio: the JWT is checked first.</summary>
[TestClass]
public class MaxioAccessTest
{
    [TestMethod]
    [DataRow("GET", "api/plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/subscriptions/1")]
    [DataRow("POST", "api/subscriptions/1/pause")]
    [DataRow("GET", "api/subscriptions/1/usage?date=2026-01-01")]
    [DataRow("POST", "api/admin/plans")]
    public async Task RefusesCallersWithoutAToken(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(method, route, null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffRoutesRefuseShoppers(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(method, route, ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageWithAMalformedDateIsRefusedAs400()
    {
        // The date is checked before anything is asked of Maxio.
        var response = await ProgramTest.NewClient.SendAsync(Request("GET", "api/subscriptions/1/usage?date=03-12-2026", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static HttpRequestMessage Request(string method, string route, string? token)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method != "GET") { request.Content = new StringContent("{}", Encoding.UTF8, "application/json"); }
        if (token is not null) { request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); }
        return request;
    }
}
