using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real host, which talks to the Maxio sandbox using the Maxio:* settings
/// from user-secrets or environment variables. Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var create = await client.PostAsync("api/admin/plans", Json("{\"name\":\"X\",\"monthlyPrice\":1,\"brand\":\"Azure\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, create.StatusCode);
        var nbd = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2099-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, nbd.StatusCode);
    }

    [TestMethod]
    public async Task PlanBrandMustBeInTheCatalog()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"X\",\"monthlyPrice\":1,\"brand\":\"No Such Brand\"}"));
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefused()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=not-a-date");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionThatIsNotTheCallersIsNotFound()
    {
        // 1 is not a subscription of this site's shopper; the answer never discloses other people's subscriptions.
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
