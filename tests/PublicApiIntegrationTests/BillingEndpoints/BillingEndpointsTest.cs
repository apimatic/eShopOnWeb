using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the Maxio sandbox: the app reads Maxio:ApiKey / Maxio:Subdomain / Maxio:Environment
/// from user-secrets or the environment (never from a file in the repository).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesAreForbiddenForShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":1}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans/1/currency-prices", Json("{\"currency\":\"EUR\",\"price\":1}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2030-01-01\"}"))).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"Ghost brand\",\"monthlyPrice\":1,\"brandId\":99999}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsNotFound()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SomeoneElsesSubscriptionIsNotFound()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
