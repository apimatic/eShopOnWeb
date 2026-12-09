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
/// End-to-end against the real Maxio sandbox (no stubs). Each run uses its own plans and shopper,
/// so repeated runs do not collide.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient As(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r, HttpStatusCode expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, r.StatusCode, body);
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseAShopper()
    {
        var shopper = As(ApiTokenHelper.GetShopperToken("shopper@example.com"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task PlanWithAnUnknownBrandIsRefused()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "No such brand plan", monthlyPrice = 5, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var userName = $"it-{suffix}@example.com";
        var shopper = As(ApiTokenHelper.GetShopperToken(userName));
        var other = As(ApiTokenHelper.GetShopperToken($"other-{suffix}@example.com"));

        // staff add two plans under a catalog brand
        var brands = await Json(await admin.GetAsync("api/catalog-brands"), HttpStatusCode.OK);
        var brand = brands.GetProperty("catalogBrands")[0].GetProperty("name").GetString()!;
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT Plan A {suffix}", monthlyPrice = 9.99m, brand }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT Plan B {suffix}", monthlyPrice = 19.5m, brand }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        var planAId = planA.GetProperty("planId").GetInt32();

        // a duplicate plan is a conflict
        var dup = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT Plan A {suffix}", monthlyPrice = 9.99m, brand });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode, await dup.Content.ReadAsStringAsync());

        // shoppers list plans
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // subscribe: unknown plan refused, known plan accepted, several plans at once
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        var subA = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var idA = subA.GetProperty("subscriptionId").GetInt32();
        var subB = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        var idB = subB.GetProperty("subscriptionId").GetInt32();
        Assert.AreNotEqual(idA, idB);

        // the page, with paid; another shopper cannot see it
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsTrue(page.TryGetProperty("paid", out _));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{idA}/pause", null)).StatusCode);

        // pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/resume", null), HttpStatusCode.OK);
        Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());

        // usage on a day
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("components").ValueKind);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=nope")).StatusCode);

        // staff next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date }), HttpStatusCode.OK);
        Assert.IsTrue(billed.GetProperty("nextBillingAt").GetString()!.StartsWith(date), billed.ToString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date = "2020-01-01" })).StatusCode);

        // switch while active
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // cancel, switch while cancelled, restart
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switchedCancelled = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idB}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, switchedCancelled.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{idB}/restart", null), HttpStatusCode.OK);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());

        // currency price: only a currency the site defines is accepted. Ask with a currency; when the
        // endpoint answers 400 it names the allowed ones (or says there are none).
        var tryCurrency = "EUR";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var cp = await admin.PostAsJsonAsync($"api/admin/plans/{planAId}/currency-prices", new { currency = tryCurrency, price = 8.5m });
            var cpBody = await cp.Content.ReadAsStringAsync();
            Console.WriteLine("CURRENCY PRICE: " + (int)cp.StatusCode + " " + cpBody);
            if (cp.StatusCode == HttpStatusCode.Created) return;
            Assert.AreEqual(HttpStatusCode.BadRequest, cp.StatusCode, cpBody);
            var marker = "Allowed: ";
            var at = cpBody.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return; // the site defines no other currency: refusing with a reason is the right answer
            tryCurrency = cpBody.Substring(at + marker.Length, 3);
        }
        Assert.Fail("the site's own allowed currency was refused");
    }
}
