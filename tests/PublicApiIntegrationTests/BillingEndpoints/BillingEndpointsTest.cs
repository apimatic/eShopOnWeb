using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These talk to the real Maxio sandbox site configured through the Maxio: settings (user-secrets).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpRequestMessage Req(HttpMethod m, string url, string? token, string? json = null)
    {
        var r = new HttpRequestMessage(m, url);
        if (token != null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json != null) r.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return r;
    }

    [TestMethod]
    [DataRow("GET", "api/plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/subscriptions/1")]
    [DataRow("POST", "api/subscriptions/1/pause")]
    [DataRow("GET", "api/subscriptions/1/usage?date=2026-01-01")]
    [DataRow("POST", "api/admin/plans")]
    public async Task RequiresAToken(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(Req(new HttpMethod(method), url, null, "{}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task AdminRoutesRefuseShoppers(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(Req(new HttpMethod(method), url, ApiTokenHelper.GetNormalUserToken(), "{}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlansComeFromMaxio()
    {
        var response = await ProgramTest.NewClient.SendAsync(Req(HttpMethod.Get, "api/plans", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Array, doc.RootElement.GetProperty("plans").ValueKind);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWithAReason()
    {
        var response = await ProgramTest.NewClient.SendAsync(Req(HttpMethod.Post, "api/admin/plans", ApiTokenHelper.GetAdminUserToken(),
            "{\"name\":\"Nope\",\"monthlyPrice\":5,\"brand\":999999}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "brand");
    }

    [TestMethod]
    public async Task ASubscriptionOfSomeoneElseIsNotFound()
    {
        var response = await ProgramTest.NewClient.SendAsync(Req(HttpMethod.Get, "api/subscriptions/1", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
