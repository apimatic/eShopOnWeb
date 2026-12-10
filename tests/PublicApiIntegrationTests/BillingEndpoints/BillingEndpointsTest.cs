using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real Maxio sandbox configured through the Maxio: settings (user-secrets).
/// </summary>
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

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ClientFor(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brand\":\"Azure\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, created.StatusCode);
        var currency = await client.PostAsync("api/admin/plans/1/currency-prices", Json("{\"currency\":\"EUR\",\"price\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, currency.StatusCode);
        var date = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2099-01-01\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task UsageRejectsABadDate()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=10-12-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json("{\"name\":\"Probe\",\"monthlyPrice\":1,\"brand\":\"No Such Brand\"}"));
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefused()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan-handle-xyz\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionOfSomeoneElseIsNotFound()
    {
        // 1 is not a subscription of this shopper (or does not exist): both answer 404
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
