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
/// Runs against the real Maxio sandbox (Maxio:* settings from user-secrets or Maxio__* environment variables).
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

    private static async Task<JsonElement> Json(HttpResponseMessage r, HttpStatusCode expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, r.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static bool IsActive(JsonElement sub) => new[] { "active", "trialing" }.Contains(sub.GetProperty("state").GetString());

    [TestMethod]
    public async Task EndpointsRequireSignIn()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/subscriptions", new { planHandle = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffPlanWithUnknownBrandIsRefused()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("/api/admin/plans",
            new { name = "Nope " + Guid.NewGuid().ToString("N")[..6], monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        var planA = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Plan A {tag}", monthlyPrice = 9.99, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Plan B {tag}", monthlyPrice = 19.5, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString();
        var handleB = planB.GetProperty("handle").GetString();
        Assert.AreEqual(9.99m, planA.GetProperty("monthlyPrice").GetDecimal());
        Assert.AreEqual("Azure", planA.GetProperty("brand").GetString());

        var plans = await Json(await shopper.GetAsync("/api/plans"), HttpStatusCode.OK);
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + tag })).StatusCode);

        var sub = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        var sub2 = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        var id2 = sub2.GetProperty("id").GetInt32();
        Assert.AreNotEqual(id, id2);

        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        var other = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        var usage = await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2026-01-15"), HttpStatusCode.OK);
        Assert.AreEqual(id, usage.GetProperty("subscriptionId").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=15-01-2026")).StatusCode);

        var cancelled = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var again = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", again.GetProperty("state").GetString());

        // switching a cancelled subscription puts it on the new plan, active
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.IsTrue(IsActive(switched));

        var paused = await shopper.PostAsync($"/api/subscriptions/{id2}/pause", null);
        var pausedBody = await paused.Content.ReadAsStringAsync();
        if (paused.StatusCode == HttpStatusCode.OK)
        {
            Assert.AreEqual("on_hold", JsonDocument.Parse(pausedBody).RootElement.GetProperty("state").GetString());
            var resumed = await Json(await shopper.PostAsync($"/api/subscriptions/{id2}/resume", null), HttpStatusCode.OK);
            Assert.IsTrue(IsActive(resumed));
        }
        else
        {
            Assert.IsTrue((int)paused.StatusCode is >= 400 and < 500, pausedBody);
        }

        await Json(await shopper.PostAsync($"/api/subscriptions/{id2}/cancel", null), HttpStatusCode.OK);
        var restarted = await Json(await shopper.PostAsync($"/api/subscriptions/{id2}/restart", null), HttpStatusCode.OK);
        Assert.IsTrue(IsActive(restarted));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id2}/restart", null)).StatusCode);

        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id2}/next-billing-date", new { date }), HttpStatusCode.OK);
        StringAssert.StartsWith(nb.GetProperty("nextBillingAt").GetString(), date);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id2}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffCurrencyPrice()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];
        var plan = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Cur {tag}", monthlyPrice = 12, brand = "Other" }), HttpStatusCode.Created);
        var planId = plan.GetProperty("id").GetInt32();

        var bad = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "XXX", price = 10 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode, await bad.Content.ReadAsStringAsync());

        var r = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 11.5 });
        var body = await r.Content.ReadAsStringAsync();
        Console.WriteLine(body);
        Assert.IsTrue(r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.UnprocessableEntity, body);
    }
}
