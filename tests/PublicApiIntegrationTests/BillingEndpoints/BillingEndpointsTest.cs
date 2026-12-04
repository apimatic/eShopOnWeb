using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real app and the Maxio sandbox configured in user-secrets (Maxio:* keys).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "/api/plans")]
    [DataRow("POST", "/api/subscriptions")]
    [DataRow("GET", "/api/subscriptions/1")]
    [DataRow("POST", "/api/subscriptions/1/pause")]
    [DataRow("GET", "/api/subscriptions/1/usage?date=2026-01-01")]
    [DataRow("POST", "/api/admin/plans")]
    [DataRow("PUT", "/api/admin/subscriptions/1/next-billing-date")]
    public async Task RequiresAToken(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "/api/admin/plans")]
    [DataRow("POST", "/api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "/api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffRoutesRefuseShoppers(string method, string url)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("/api/admin/plans", Json("{\"name\":\"X\",\"monthlyPrice\":1,\"brand\":\"No such brand\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanListPlansFromTheSandbox()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task AShopperCannotReadSomeoneElsesSubscription()
    {
        // an id that is not this shopper's: the answer must be 404, never the subscription
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
