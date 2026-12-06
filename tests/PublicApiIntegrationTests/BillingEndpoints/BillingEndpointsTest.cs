using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real Maxio sandbox (credentials come from user-secrets); Maxio is never stubbed.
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

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task BillingEndpointsRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var response = await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansThatNeedNoCard()
    {
        var response = await Shopper().GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        var plans = (await Json(response)).GetProperty("plans");
        Assert.IsTrue(plans.GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task SubscribeRefusesAPlanTheShopIsNotOffering()
    {
        var response = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedBeforeMaxioIsCalled()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 5, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Catalog brands");
    }

    [TestMethod]
    public async Task UsageNeedsARealDate()
    {
        var response = await Shopper().GetAsync("api/subscriptions/1/usage?date=2026-02-31");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAndOwnership()
    {
        var shopper = Shopper();
        var plans = (await Json(await shopper.GetAsync("api/plans"))).GetProperty("plans").EnumerateArray().ToList();
        var a = plans.First(p => p.GetProperty("handle").GetString() == "basic-plan").GetProperty("handle").GetString();
        var b = plans.First(p => p.GetProperty("handle").GetString() == "eshop-pro").GetProperty("handle").GetString();

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = a });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("id").GetInt32();
        var path = $"api/subscriptions/{id}";

        // paid is false while money is owed
        var page = await Json(await shopper.GetAsync(path));
        Assert.AreEqual(a, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // someone else's subscription looks like an unknown one
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().GetAsync(path)).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync(path + "/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync(path + "/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync(path + "/resume", null))).GetProperty("state").GetString());

        // cancel, switch while cancelled, restart
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync(path + "/cancel", null))).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync(path + "/switch", new { planHandle = b }));
        Assert.AreEqual(b, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync(path + "/restart", null))).GetProperty("state").GetString());

        // usage for a day
        var usage = await shopper.GetAsync(path + "/usage?date=" + DateTime.UtcNow.ToString("yyyy-MM-dd"));
        usage.EnsureSuccessStatusCode();

        // staff move the next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var moved = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(await shopper.GetAsync(path))).GetProperty("currentPeriodEndsAt").GetString(), date);
    }
}
