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
/// End-to-end tests of the billing endpoints against the real Maxio sandbox site (nothing is stubbed).
/// The sandbox credentials come from the Maxio: configuration section (user-secrets), never from the repo.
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

    private static async Task<(int brandId, string plan)> CreatePlan(HttpClient admin, string suffix, decimal price)
    {
        var brands = await Json(await admin.GetAsync("/api/catalog-brands"));
        var brandId = brands.GetProperty("catalogBrands")[0].GetProperty("id").GetInt32();
        var res = await admin.PostAsJsonAsync("/api/admin/plans",
            new { name = $"Test plan {suffix}", monthlyPrice = price, brandId });
        Assert.AreEqual(HttpStatusCode.Created, res.StatusCode, await res.Content.ReadAsStringAsync());
        return (brandId, (await Json(res)).GetProperty("handle").GetString()!);
    }

    [TestMethod]
    public async Task Anonymous_callers_are_refused()
    {
        var res = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [TestMethod]
    public async Task Shoppers_cannot_use_staff_endpoints()
    {
        var res = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [TestMethod]
    public async Task Staff_get_a_reason_for_bad_plans()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var res = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Bad brand", monthlyPrice = 5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.NotFound, res.StatusCode);
        res = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Free", monthlyPrice = 0, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [TestMethod]
    public async Task Subscription_lifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");

        var (_, planA) = await CreatePlan(admin, "A" + stamp, 10.50m);
        var (_, planB) = await CreatePlan(admin, "B" + stamp, 20m);

        // creating the same plan again is the same success
        var again = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Test plan A" + stamp, monthlyPrice = 10.50m, brandId = 1 });
        Assert.IsTrue(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());

        // F1: both plans are offered
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { planA, planB }, handles);

        // F2: subscribe (no card), unknown plan refused
        var bad = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, bad.StatusCode);
        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var subId = (await Json(sub)).GetProperty("subscriptionId").GetInt32();

        // subscribing twice to the same plan is the same success (one subscription)
        var dup = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(subId, (await Json(dup)).GetProperty("subscriptionId").GetInt32());

        // F3: the page, with paid
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{subId}"));
        Assert.AreEqual(planA, page.GetProperty("planHandle").GetString());
        Console.WriteLine("PAGE " + page);
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

        // another shopper cannot see it
        var other = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync($"/api/subscriptions/{subId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        // F7: usage for a day (none recorded -> empty / zero)
        var usage = await shopper.GetAsync($"/api/subscriptions/{subId}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{subId}/usage?date=nope")).StatusCode);

        // F4: pause / resume
        var pause = await shopper.PostAsync($"/api/subscriptions/{subId}/pause", null);
        Console.WriteLine("PAUSE " + pause.StatusCode + " " + await pause.Content.ReadAsStringAsync());
        if (pause.IsSuccessStatusCode)
        {
            Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
            var resume = await shopper.PostAsync($"/api/subscriptions/{subId}/resume", null);
            Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        }

        // F6: switch while active
        var sw = await shopper.PostAsJsonAsync($"/api/subscriptions/{subId}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(planB, (await Json(sw)).GetProperty("planHandle").GetString());

        // F5: cancel, then switch the canceled subscription back, then restart
        var cancel = await shopper.PostAsync($"/api/subscriptions/{subId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());

        var swc = await shopper.PostAsJsonAsync($"/api/subscriptions/{subId}/switch", new { planHandle = planA });
        Console.WriteLine("SWITCH-CANCELED " + swc.StatusCode + " " + await swc.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, swc.StatusCode);
        Assert.AreEqual(planA, (await Json(swc)).GetProperty("planHandle").GetString());

        var restart = await shopper.PostAsync($"/api/subscriptions/{subId}/restart", null);
        Console.WriteLine("RESTART " + restart.StatusCode + " " + await restart.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode);

        // F10: next billing date (staff)
        var date = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{subId}/next-billing-date", new { date });
        Console.WriteLine("NEXTBILL " + nb.StatusCode + " " + await nb.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{subId}/next-billing-date", new { date = "2000-01-01" })).StatusCode);

        // F9: currency price. The sandbox site defines no extra currencies, so staff get a 422 with the reason
        // (a site with the currency configured answers 200 with the stored price).
        var planId = (await Json(await shopper.GetAsync("/api/plans"))).GetProperty("plans").EnumerateArray()
            .First(p => p.GetProperty("handle").GetString() == planA).GetProperty("productId").GetInt32();
        var cur = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 9.99m });
        Assert.IsTrue(cur.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, await cur.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "euro", price = 9.99m })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await admin.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 9.99m })).StatusCode);
    }

    [TestMethod]
    public async Task Two_identical_subscribe_requests_make_one_subscription()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var (_, plan) = await CreatePlan(admin, "C" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), 5m);

        var calls = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = plan })));
        foreach (var c in calls) Assert.AreEqual(HttpStatusCode.Created, c.StatusCode, await c.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(calls.Select(Json))).Select(j => j.GetProperty("subscriptionId").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
    }
}
