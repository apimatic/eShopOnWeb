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
/// Runs against the real Maxio sandbox named by the Maxio: configuration (user-secrets). Nothing is stubbed.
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

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<string> NewPlanAsync(HttpClient admin, string suffix)
    {
        var name = $"IT{Guid.NewGuid():N}"[..14] + suffix;
        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name, monthlyPrice = 4.25, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        return (await Json(created)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandAndPlanAreRefusedWithAReason()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var brand = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, brand.StatusCode);
        StringAssert.Contains(await brand.Content.ReadAsStringAsync(), "brand");

        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var unknown = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscriptionLifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var handleA = await NewPlanAsync(admin, "A");
        var handleB = await NewPlanAsync(admin, "B");

        // the new plan is offered
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        var offered = false;
        foreach (var p in plans.GetProperty("plans").EnumerateArray())
            offered |= p.GetProperty("handle").GetString() == handleA;
        Assert.IsTrue(offered, "a plan staff just added is offered");

        // subscribe, twice: the second request is a repeat
        var created = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var id = (await Json(created)).GetProperty("subscriptionId").GetInt32();
        var again = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Json(again)).GetProperty("subscriptionId").GetInt32());

        // the page: money is owed on a fresh paid plan
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // another shopper can't see it
        var other = await admin.GetAsync($"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsync($"/api/subscriptions/{id}/cancel", null)).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // cancel, then switch the cancelled subscription to another plan: it ends up active on the new plan
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // cancel and restart
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // usage for a day: valid shape, bad date refused
        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff move the next billing date
        var moved = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd") }));
        StringAssert.StartsWith(moved.GetProperty("currentPeriodEndsAt").GetString(), DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // leave nothing live behind
        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }
}
