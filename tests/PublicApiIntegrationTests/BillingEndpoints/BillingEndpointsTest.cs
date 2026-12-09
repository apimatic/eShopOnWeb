using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox: the Maxio:* settings come from user-secrets
/// (or the environment), never from a file in this repository.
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

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/plans")]
    [DataRow("GET", "api/subscriptions/1")]
    [DataRow("POST", "api/subscriptions/1/pause")]
    public async Task ShopperEndpointsRequireSignIn(string method, string url)
    {
        var response = await ClientFor(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffEndpointsRejectShoppers(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") };
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSeesPlansFromTheSandbox()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRefusedWith4xx()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task BadUsageDateIsRefusedWith400()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=not-a-date");
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task NewPlanForUnknownBrandIsRefusedWith400()
    {
        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":5,\"brand\":\"No such brand\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
