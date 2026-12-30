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
/// Runs against the real Maxio sandbox (credentials come from user-secrets: Maxio:ApiKey, Maxio:Subdomain,
/// Maxio:Environment). Nothing is stubbed.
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

    private static HttpClient Shopper => As(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => As(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var response = await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanWithUnknownBrandIsRefusedWithAReason()
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand" });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not a brand in the catalog");
    }

    [TestMethod]
    public async Task StaffPlanShowsUpInPlansAndShopperCanHoldItOnce()
    {
        var name = "IT " + Guid.NewGuid().ToString("N")[..8];
        var created = await Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.5, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = await Json(created);
        var handle = plan.GetProperty("handle").GetString()!;
        Assert.AreEqual(".NET", plan.GetProperty("brand").GetString());

        var plans = await Json(await Shopper.GetAsync("api/plans"));
        var listed = false;
        foreach (var p in plans.GetProperty("plans").EnumerateArray())
            listed |= p.GetProperty("handle").GetString() == handle;
        Assert.IsTrue(listed);

        var first = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var sub = await Json(first);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a priced plan with an open invoice is not paid");

        var again = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Json(again)).GetProperty("id").GetInt32());

        // another user cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        var paused = await Shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual("on_hold", (await Json(paused)).GetProperty("state").GetString());
        var resumed = await Shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await Json(resumed)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        var cancelled = await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await Json(cancelled)).GetProperty("state").GetString());
        var restarted = await Shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual("active", (await Json(restarted)).GetProperty("state").GetString());

        var usage = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billing = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(billing)).GetProperty("nextBillingAt").GetString(), date);

        await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
