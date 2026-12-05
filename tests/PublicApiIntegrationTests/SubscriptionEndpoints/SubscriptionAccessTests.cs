using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Identity, role and input checks that are answered before Maxio is called.</summary>
[TestClass]
public class SubscriptionAccessTests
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
        var response = await ClientFor(null).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresSignIn()
    {
        var response = await ClientFor(null).PostAsync("/api/subscriptions", Json("{\"planHandle\":\"x\"}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("/api/admin/plans", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("/api/admin/plans/1/currency-prices", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("/api/admin/subscriptions/1/next-billing-date", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAnIsoDate()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("/api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsAName()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("/api/admin/plans", Json("{\"monthlyPrice\":5,\"brand\":\"Azure\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanBrandMustBeInTheCatalog()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("/api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":5,\"brand\":\"NoSuchBrand\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateMustBeInTheFuture()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PutAsync("/api/admin/subscriptions/1/next-billing-date", Json("{\"nextBillingDate\":\"2000-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
