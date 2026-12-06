using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Checks that need no Maxio call: identity, role and input validation happen first.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ClientFor(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresSignIn()
    {
        var response = await ClientFor(null).PostAsync("api/subscriptions", Json("{\"planHandle\":\"x\"}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffRoutesAreForbiddenForShoppers(string method, string route)
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), route) { Content = Json("{}") });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageRejectsAMalformedDate()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=12/05/2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanRejectsABrandOutsideTheCatalog()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans",
            Json("{\"name\":\"Gold\",\"monthlyPrice\":9.99,\"brand\":\"No Such Brand\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateRejectsAPastDate()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2001-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
