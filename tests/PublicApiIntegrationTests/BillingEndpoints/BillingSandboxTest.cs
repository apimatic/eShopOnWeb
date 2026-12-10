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
/// Runs against the real Maxio sandbox site (credentials come from the Maxio: user-secrets; nothing is stubbed).
/// </summary>
[TestClass]
public class BillingSandboxTest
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
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task AuthIsRequiredAndAdminRoleIsEnforced()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("/api/plans")).StatusCode);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { nextBillingDate = "2999-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task FullLifecycleAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // a brand outside the catalog is refused with a 4xx
        var bad = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Bad {suffix}", monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode);

        var planA = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Plan A {suffix}", monthlyPrice = 12.5, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Plan B {suffix}", monthlyPrice = 20, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(1250, planA.GetProperty("priceInCents").GetInt64());

        var plans = await Json(await shopper.GetAsync("/api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // unknown plan -> 404, not a server error
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        var sub = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA })).StatusCode);

        // a second plan at the same time is fine
        var sub2 = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, sub2.GetProperty("id").GetInt32());

        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsTrue(page.GetProperty("paid").ValueKind is JsonValueKind.True or JsonValueKind.False);

        // another user cannot see it
        var other = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // pause / resume
        var paused = await shopper.PostAsync($"/api/subscriptions/{id}/pause", null);
        if (paused.StatusCode == HttpStatusCode.OK)
        {
            Assert.AreEqual("on_hold", (await Json(paused, HttpStatusCode.OK)).GetProperty("state").GetString());
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/pause", null)).StatusCode);
            await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        }
        else
        {
            Assert.IsTrue((int)paused.StatusCode is >= 400 and < 500, "pause refusal must be a 4xx");
        }

        // usage
        var usage = await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("usages").ValueKind);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=nope")).StatusCode);

        // cancel, restart, switch
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)).StatusCode);
        var restarted = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());

        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // switching a cancelled subscription puts it on the new plan, active
        await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        var back = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleA });
        var backBody = await back.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, back.StatusCode, backBody);
        var backJson = JsonDocument.Parse(backBody).RootElement;
        Assert.AreEqual(handleA, backJson.GetProperty("planHandle").GetString());
        Assert.IsTrue(backJson.GetProperty("state").GetString() is "active" or "trialing");

        // staff: next billing date
        var when = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var nb = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = when }), HttpStatusCode.OK);
        Assert.IsTrue(nb.TryGetProperty("currentPeriodEndsAt", out var ends));
        Assert.IsTrue(ends.GetString()!.StartsWith(when[..7]), ends.GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = "2001-01-01" })).StatusCode);

        // staff: currency price - success, or a 4xx with a reason (e.g. no extra currency on the sandbox site)
        var planId = planA.GetProperty("id").GetInt32();
        var cp = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 11 });
        Assert.IsTrue((int)cp.StatusCode is 200 or (>= 400 and < 500), await cp.Content.ReadAsStringAsync());
    }
}
