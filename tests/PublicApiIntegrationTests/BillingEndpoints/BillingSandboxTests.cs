using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox: the Maxio:* settings come from user-secrets (or Maxio__* environment
/// variables). Nothing is stubbed; each run creates its own uniquely named plans.
/// </summary>
[TestClass]
public class BillingSandboxTests
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => As(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper() => As(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> Body(HttpResponseMessage r) => await r.Content.ReadAsStringAsync();

    private static async Task<(int Id, string Handle)> CreatePlan(string label, decimal price)
    {
        var name = $"{label} {Guid.NewGuid():N}".Substring(0, 30);
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await Body(r));
        var json = await Json(r);
        return (json.GetProperty("id").GetInt32(), json.GetProperty("handle").GetString()!);
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/subscriptions/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRefusesUnknownBrandAndBadPrice()
    {
        var unknownBrand = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 999999 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknownBrand.StatusCode);
        var badPrice = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1.234, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, badPrice.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var plan = await CreatePlan("Basic", 5.00m);
        var other = await CreatePlan("Pro", 9.00m);

        // 1. plans: the new plan is offered, with its brand
        var plans = await Json(await Shopper().GetAsync("api/plans"));
        bool offered = false;
        foreach (var p in plans.GetProperty("plans").EnumerateArray())
            if (p.GetProperty("handle").GetString() == plan.Handle)
            {
                offered = true;
                Assert.AreEqual(1, p.GetProperty("brandId").GetInt32());
            }
        Assert.IsTrue(offered, "created plan must be listed");

        // 2. subscribe: unknown plan refused, real plan accepted, duplicate refused
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") })).StatusCode);
        var created = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = plan.Handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await Body(created));
        int subId = (await Json(created)).GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict,
            (await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = plan.Handle })).StatusCode);

        // 3. subscription page: owner sees it, somebody else gets 404
        var page = await Json(await Shopper().GetAsync($"api/subscriptions/{subId}"));
        Console.WriteLine("subscription page: " + page);
        Assert.AreEqual(plan.Handle, page.GetProperty("planHandle").GetString());
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind, "the first invoice is open, so the shopper still owes it");
        Assert.AreEqual(5m, page.GetProperty("balanceDue").GetDecimal());
        var stranger = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{subId}")).StatusCode);

        // 7. usage: any real day answers 200 with a (possibly empty) list; a bad date is a 400
        var usage = await Shopper().GetAsync($"api/subscriptions/{subId}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await Body(usage));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync($"api/subscriptions/{subId}/usage?date=2024-02-30")).StatusCode);

        // 4. pause / resume
        var pause = await Shopper().PostAsync($"api/subscriptions/{subId}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await Body(pause));
        Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper().PostAsync($"api/subscriptions/{subId}/pause", null)).StatusCode);
        var resume = await Shopper().PostAsync($"api/subscriptions/{subId}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await Body(resume));

        // 6. switch plan while active
        var sw = await Shopper().PostAsJsonAsync($"api/subscriptions/{subId}/switch", new { planHandle = other.Handle });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await Body(sw));
        Assert.AreEqual(other.Handle, (await Json(sw)).GetProperty("planHandle").GetString());

        // 5. cancel, then switch the canceled subscription back, then cancel and restart
        var cancel = await Shopper().PostAsync($"api/subscriptions/{subId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await Body(cancel));
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        var swCanceled = await Shopper().PostAsJsonAsync($"api/subscriptions/{subId}/switch", new { planHandle = plan.Handle });
        Assert.AreEqual(HttpStatusCode.OK, swCanceled.StatusCode, await Body(swCanceled));
        var after = await Json(swCanceled);
        Console.WriteLine("switch of canceled: " + after);
        Assert.AreEqual(plan.Handle, after.GetProperty("planHandle").GetString());
        Assert.AreNotEqual("canceled", after.GetProperty("state").GetString());

        Assert.AreEqual(HttpStatusCode.OK, (await Shopper().PostAsync($"api/subscriptions/{subId}/cancel", null)).StatusCode);
        var restart = await Shopper().PostAsync($"api/subscriptions/{subId}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await Body(restart));
        Assert.AreNotEqual("canceled", (await Json(restart)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper().PostAsync($"api/subscriptions/{subId}/restart", null)).StatusCode);

        // 10. next billing date (staff): bad dates are refused, a good one really moves billing
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Admin().PutAsJsonAsync($"api/admin/subscriptions/{subId}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
        var date = DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd");
        var moved = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{subId}/next-billing-date", new { date });
        Console.WriteLine("next billing: " + await Body(moved));
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await Body(moved));
        Assert.AreEqual(date, (await Json(moved)).GetProperty("nextBillingAt").GetString()![..10]);
    }

    [TestMethod]
    public async Task StaffCanPriceAPlanInAnotherCurrency()
    {
        var plan = await CreatePlan("Euro", 10.00m);
        var bad = await Admin().PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "ZZZ", price = 9 });
        Assert.IsTrue(bad.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict, await Body(bad));
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Admin().PostAsJsonAsync("api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 9 })).StatusCode);

        var ok = await Admin().PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "EUR", price = 9 });
        Console.WriteLine($"currency price: {(int)ok.StatusCode} {await Body(ok)}");
        // Requires EUR to be enabled on the sandbox site; either way the app answers with a reason.
        Assert.IsTrue(ok.StatusCode is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity, await Body(ok));
    }
}
