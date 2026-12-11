using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox configured through the Maxio: settings (user-secrets).</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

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
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.TryGetProperty("plans", out _));
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans", Json(new { name = "x", price = 1, brand = ".NET" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans/1/currency-prices", Json(new { currency = "EUR", price = 1 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json(new { nextBillingDate = "2099-01-01" }))).StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRejectedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json(new { name = "x", price = 1, brand = "NoSuchBrand" }));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "catalog brand");
    }

    [TestMethod]
    public async Task SubscriptionOfSomeoneElseIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRejected()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan-handle" }));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
