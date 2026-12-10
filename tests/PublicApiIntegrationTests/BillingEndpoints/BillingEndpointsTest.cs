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
/// Runs against the real Maxio sandbox (settings come from the Maxio: section: user-secrets or Maxio__* variables).
/// Nothing in Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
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
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2999-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task AdminCreatePlanRejectsUnknownBrand()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRejectsUnknownPlan()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
    }

    [TestMethod]
    public async Task ForeignOrMissingSubscriptionIsNotFound()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.GetAsync("api/subscriptions/2147000000");
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans under catalog brands
        var a = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + suffix, monthlyPrice = 9.99, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var planA = await Json(a);
        var b = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + suffix, monthlyPrice = 19, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode, await b.Content.ReadAsStringAsync());
        var planB = await Json(b);
        Assert.AreEqual("Azure", planA.GetProperty("brand").GetString());

        // shopper sees the plans
        var plans = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
        StringAssert.Contains(await plans.Content.ReadAsStringAsync(), planA.GetProperty("handle").GetString()!);

        // subscribe (no card); the same plan twice is refused
        var s = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Created, s.StatusCode, await s.Content.ReadAsStringAsync());
        var sub = await Json(s);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        var dup = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        var get = await shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, get.StatusCode);
        Assert.IsTrue((await Json(get)).TryGetProperty("paid", out _));

        // another user (the staff user, a different customer) cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // resume while active is refused; pause then resume
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());

        // usage for a day
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=bad")).StatusCode);

        // staff set the next billing date
        var next = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        Assert.AreEqual(next, (await Json(nb)).GetProperty("date").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2000-01-01" })).StatusCode);

        // cancel; cancel again is refused; switch the cancelled subscription; cancel and restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(planB.GetProperty("handle").GetString(), (await Json(sw)).GetProperty("planHandle").GetString());

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());

        // cleanup
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task CurrencyPriceIsCreatedOrRefusedWithAReason()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var plan = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Cur " + Guid.NewGuid().ToString("N")[..8], monthlyPrice = 10, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, plan.StatusCode, await plan.Content.ReadAsStringAsync());
        var planId = (await Json(plan)).GetProperty("planId").GetInt32();

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await admin.PostAsJsonAsync("api/admin/plans/2147000000/currency-prices", new { currency = "EUR", price = 9 })).StatusCode);
        var bad = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 9 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Console.WriteLine("ZZZ: " + await bad.Content.ReadAsStringAsync());

        var ok = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 9.5 });
        Console.WriteLine($"EUR: {(int)ok.StatusCode} " + await ok.Content.ReadAsStringAsync());
        Assert.IsTrue(ok.StatusCode is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity);
    }
}
