using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests call the real Maxio sandbox (credentials from user-secrets / the Maxio: configuration section);
/// nothing is stubbed. The host refuses to start without them, so a missing secret fails loudly.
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

    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Shopper(string name) => Client(ApiTokenHelper.CreateToken(name, new string[0]));

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRejectShoppers()
    {
        var shopper = Shopper("rkr-shopper@example.com");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "No Such Brand", monthlyPrice = 1, brand = "Not A Catalog Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanCannotBeSubscribed()
    {
        var response = await Shopper("rkr-shopper@example.com").PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var user = $"rkr-{suffix}@example.com";
        var admin = Admin();
        var shopper = Shopper(user);

        // staff add two plans under a catalog brand
        var a = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"RKR A {suffix}", monthlyPrice = 4.5m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var b = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"RKR B {suffix}", monthlyPrice = 9m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode);
        var planA = (await Json(a)).GetProperty("handle").GetString()!;
        var planB = (await Json(b)).GetProperty("handle").GetString()!;

        // the shopper sees both
        var plans = await (await shopper.GetAsync("api/plans")).Content.ReadAsStringAsync();
        StringAssert.Contains(plans, planA);
        StringAssert.Contains(plans, planB);

        // subscribe, owing money
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Json(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean());

        // another shopper cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper("rkr-other@example.com").GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // cancel, then switch the cancelled subscription: it ends active on the new plan
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());

        // cancel and restart
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // usage: strict date, and an empty day
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=tomorrow")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2020-01-01")).StatusCode);

        // staff set the next billing date
        var next = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2000-01-01" })).StatusCode);

        // leave the sandbox tidy
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
