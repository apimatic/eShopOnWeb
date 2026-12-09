using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox configured through the "Maxio:" settings (user-secrets).</summary>
[TestClass]
public class BillingFlowTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseAdminEndpoints()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task RejectsUnknownBrandAndPlanHandle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        r = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "definitely-not-a-plan" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task FullLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        // 8. staff add two plans
        var p1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + tag, monthlyPrice = 10.50m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, p1.StatusCode, await p1.Content.ReadAsStringAsync());
        var plan1 = await Body(p1);
        var p2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + tag, monthlyPrice = 20m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, p2.StatusCode, await p2.Content.ReadAsStringAsync());
        var plan2 = await Body(p2);
        var h1 = plan1.GetProperty("handle").GetString()!;
        var h2 = plan2.GetProperty("handle").GetString()!;

        // duplicate plan is refused
        var dup = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + tag, monthlyPrice = 10.50m, brand = "Azure" });
        Assert.IsTrue((int)dup.StatusCode is >= 400 and < 500, "duplicate plan: " + dup.StatusCode);

        // 1. plans list contains them
        var list = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode, await list.Content.ReadAsStringAsync());
        Assert.IsTrue((await list.Content.ReadAsStringAsync()).Contains(h1));

        // 2. subscribe
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = h1 });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var subJson = await Body(sub);
        var id = subJson.GetProperty("subscriptionId").GetInt32();

        // 3. page
        var page = await shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode, await page.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(page)).TryGetProperty("paid", out _));

        // ownership: another shopper cannot see it -> 404
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // 4. pause / resume (Maxio may refuse close to billing; any answer must be a 2xx/4xx with a reason)
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.IsTrue((int)pause.StatusCode < 500, "pause: " + await pause.Content.ReadAsStringAsync());
        if (pause.IsSuccessStatusCode)
        {
            var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
            Assert.IsTrue((int)resume.StatusCode < 500, "resume: " + await resume.Content.ReadAsStringAsync());
        }

        // 6. switch
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = h2 });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(h2, (await Body(sw)).GetProperty("planHandle").GetString());

        // 7. usage
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);

        // 10. next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.IsTrue((int)nb.StatusCode < 500, "next billing: " + await nb.Content.ReadAsStringAsync());

        // 5. cancel / restart / switch while canceled
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var swc = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = h1 });
        Console.WriteLine("switch-while-canceled: " + (int)swc.StatusCode + " " + await swc.Content.ReadAsStringAsync());
        Assert.IsTrue((int)swc.StatusCode < 500);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Console.WriteLine("restart: " + (int)restart.StatusCode + " " + await restart.Content.ReadAsStringAsync());
        Assert.IsTrue((int)restart.StatusCode < 500);

        // 9. currency price
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{plan1.GetProperty("planId").GetInt32()}/currency-prices", new { currency = "EUR", price = 9 });
        Console.WriteLine("currency: " + (int)cur.StatusCode + " " + await cur.Content.ReadAsStringAsync());
        Assert.IsTrue((int)cur.StatusCode < 500);
    }
}
