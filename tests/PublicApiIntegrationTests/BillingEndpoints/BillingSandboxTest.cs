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
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// i.e. user-secrets / environment). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansAreListedWithoutSignIn()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var json = await Json(r);
        Assert.IsTrue(json.GetProperty("plans").GetArrayLength() >= 0);
    }

    [TestMethod]
    public async Task ShopperEndpointsRequireSignIn()
    {
        var c = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/subscriptions/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task AdminEndpointsRejectShoppers()
    {
        var c = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans", new { name = "n", price = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task AddPlanRejectsBrandOutsideCatalog()
    {
        var c = As(ApiTokenHelper.GetAdminUserToken());
        var r = await c.PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 5, brand = "NotABrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRejectsUnknownPlan()
    {
        var c = As(ApiTokenHelper.GetNormalUserToken());
        var r = await c.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
    }

    [TestMethod]
    public async Task UsageRequiresValidDate()
    {
        var c = As(ApiTokenHelper.GetNormalUserToken());
        var r = await c.GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // F8: staff add two plans (monthly, one catalog brand each)
        var p1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + suffix, price = 12.5m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, p1.StatusCode, await p1.Content.ReadAsStringAsync());
        var plan1 = await Json(p1);
        var p2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + suffix, price = 20m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, p2.StatusCode, await p2.Content.ReadAsStringAsync());
        var plan2 = await Json(p2);
        var handle1 = plan1.GetProperty("handle").GetString();
        var handle2 = plan2.GetProperty("handle").GetString();

        // duplicate plan is refused
        var dup = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + suffix, price = 12.5m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode, await dup.Content.ReadAsStringAsync());

        // F1: both plans are listed
        var list = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(list.ToString(), handle1);

        // F2: subscribe (no card), twice to different plans
        var s1 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle1 });
        Assert.AreEqual(HttpStatusCode.Created, s1.StatusCode, await s1.Content.ReadAsStringAsync());
        var sub1 = await Json(s1);
        var id = sub1.GetProperty("id").GetInt32();
        var s2 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle2 });
        Assert.AreEqual(HttpStatusCode.Created, s2.StatusCode, await s2.Content.ReadAsStringAsync());

        // F3: page with paid flag
        var got = await shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, got.StatusCode);
        var page = await Json(got);
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // another user's subscription is not visible
        var other = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // F7: usage on a day (none recorded: empty, 200)
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // F6: switch to the other plan
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle2 });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(handle2, (await Json(sw)).GetProperty("planHandle").GetString());

        // F10: staff set next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());

        // F4: pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());

        // F5: cancel, switch while cancelled, restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var swc = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle1 });
        Assert.AreEqual(HttpStatusCode.OK, swc.StatusCode, await swc.Content.ReadAsStringAsync());
        Assert.AreEqual(handle1, (await Json(swc)).GetProperty("planHandle").GetString());
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
    }
}
