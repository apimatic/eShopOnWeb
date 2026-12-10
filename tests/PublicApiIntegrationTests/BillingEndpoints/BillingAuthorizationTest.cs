using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Role and sign-in rules of the billing routes. None of these reach Maxio.</summary>
[TestClass]
public class BillingAuthorizationTest
{
    private static HttpRequestMessage Request(HttpMethod method, string uri, string? token)
    {
        var request = new HttpRequestMessage(method, uri) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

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
    public async Task RequiresSignIn(string method, string uri)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(new HttpMethod(method), uri, null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffRoutesRefuseShoppers(string method, string uri)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(new HttpMethod(method), uri, ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
