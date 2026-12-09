using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests call the real Maxio sandbox (credentials come from the MAXIO_* environment variables,
/// mapped onto the Maxio: configuration keys by ProgramTest). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingSandboxTests
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> Body(HttpResponseMessage r) => await r.Content.ReadAsStringAsync();

    [TestMethod]
    public async Task BillingRoutesRequireAuthentication()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForShoppers()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanRejectsUnknownBrandAndBadPrice()
    {
        var admin = Admin();
        var r1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan " + Guid.NewGuid().ToString("N"), monthlyPrice = 5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r1.StatusCode, await Body(r1));
        var r2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan", monthlyPrice = -1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r2.StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstSandbox()
    {
        var admin = Admin();
        var shopper = Shopper();
        var tag = Guid.NewGuid().ToString("N")[..8];

        // 8. staff add plans (free, so the sandbox needs no card), each on a catalog brand
        var p1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + tag, monthlyPrice = 0, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, p1.StatusCode, await Body(p1));
        var plan1 = await Json(p1);
        var p2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + tag, monthlyPrice = 0, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, p2.StatusCode, await Body(p2));
        var plan2 = await Json(p2);
        var handle1 = plan1.GetProperty("handle").GetString()!;
        var handle2 = plan2.GetProperty("handle").GetString()!;

        var dup = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + tag, monthlyPrice = 0, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode, await Body(dup));

        // 1. shopper lists plans
        var list = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode, await Body(list));
        var plans = (await Json(list)).GetProperty("plans");
        Assert.IsTrue(plans.EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle1));

        // 2. subscribe; unknown plan -> 404; same plan twice -> 409; several plans at once
        var bad = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + tag });
        Assert.AreEqual(HttpStatusCode.NotFound, bad.StatusCode, await Body(bad));
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle1 });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await Body(sub));
        var id = (await Json(sub)).GetProperty("id").GetInt32();
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle1 });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode, await Body(again));
        var sub2 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle2 });
        Assert.AreEqual(HttpStatusCode.Created, sub2.StatusCode, await Body(sub2));
        Assert.AreNotEqual(id, (await Json(sub2)).GetProperty("id").GetInt32());

        // 3. the page, with paid (free plan: nothing owed)
        var page = await shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode, await Body(page));
        Assert.IsTrue((await Json(page)).GetProperty("paid").GetBoolean());

        // ownership: another shopper cannot see or change it
        var other = Client(ApiTokenHelper.GetUserToken("other" + tag + "@microsoft.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-01")).StatusCode);

        // 4. pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await Body(pause));
        Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
        var pauseAgain = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.Conflict, pauseAgain.StatusCode);
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await Body(resume));

        // 10. staff move the next billing date
        var future = DateTime.UtcNow.Date.AddDays(45).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = future });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await Body(nb));
        var nbBad = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2026-02-30" });
        Assert.AreEqual(HttpStatusCode.BadRequest, nbBad.StatusCode);

        // 7. usage for a day
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await Body(usage));
        var usageBad = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, usageBad.StatusCode);

        // 5. cancel / restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await Body(cancel));
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        var cancelAgain = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.Conflict, cancelAgain.StatusCode);

        // 6. switch a cancelled subscription to a plan the shopper does not hold
        var p3 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test C " + tag, monthlyPrice = 0, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, p3.StatusCode, await Body(p3));
        var handle3 = (await Json(p3)).GetProperty("handle").GetString()!;
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle3 });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await Body(sw));
        Assert.AreEqual(handle3, (await Json(sw)).GetProperty("planHandle").GetString());
        var swSame = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle3 });
        Assert.AreEqual(HttpStatusCode.Conflict, swSame.StatusCode);

        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await Body(restart));
        Assert.AreNotEqual("canceled", (await Json(restart)).GetProperty("state").GetString());

        // 9. a currency the site does not offer is refused with a reason; fractional prices are refused
        var planId = plan1.GetProperty("planId").GetInt32();
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 5 });
        Assert.AreEqual(HttpStatusCode.BadRequest, cur.StatusCode, await Body(cur));
        var curBad = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 5.5 });
        Assert.AreEqual(HttpStatusCode.BadRequest, curBad.StatusCode);
    }

    [TestMethod]
    public async Task PaidPlanSubscribesWithoutCardAndReportsWhatIsOwed()
    {
        var admin = Admin();
        var shopper = Client(ApiTokenHelper.GetUserToken("payer" + Guid.NewGuid().ToString("N")[..6] + "@microsoft.com"));
        var tag = Guid.NewGuid().ToString("N")[..8];
        var p = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Paid " + tag, monthlyPrice = 12.50, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, p.StatusCode, await Body(p));
        var handle = (await Json(p)).GetProperty("handle").GetString()!;

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await Body(sub));
        var json = await Json(sub);
        var id = json.GetProperty("id").GetInt32();

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        var balance = page.GetProperty("balanceInCents").GetInt64();
        Assert.AreEqual(balance <= 0, page.GetProperty("paid").GetBoolean());
        Console.WriteLine($"paid-plan balance={balance} paid={page.GetProperty("paid").GetBoolean()}");
    }
}
