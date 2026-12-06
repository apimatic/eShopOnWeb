using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

[TestClass]
public class BillingAuthorizationTests
{
    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "/api/plans")]
    [DataRow("POST", "/api/subscriptions")]
    [DataRow("GET", "/api/subscriptions/1")]
    [DataRow("POST", "/api/subscriptions/1/pause")]
    [DataRow("GET", "/api/subscriptions/1/usage?date=2026-01-01")]
    [DataRow("POST", "/api/admin/plans")]
    [DataRow("PUT", "/api/admin/subscriptions/1/next-billing-date")]
    public async Task RejectsAnonymousCallers(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("POST", "/api/admin/plans")]
    [DataRow("POST", "/api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "/api/admin/subscriptions/1/next-billing-date")]
    public async Task RejectsShoppersOnStaffEndpoints(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task RefusesAMalformedUsageDateWithAReason()
    {
        // The date is checked before Maxio is called, so this needs no network.
        var client = ProgramTest.NewClient;
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/subscriptions/1/usage?date=2026-13-45");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "YYYY-MM-DD");
    }
}
