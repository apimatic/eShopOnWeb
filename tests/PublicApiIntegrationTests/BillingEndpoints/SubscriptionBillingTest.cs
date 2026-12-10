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
/// Runs against the real Maxio sandbox through the real SDK client (nothing is stubbed). The sandbox credentials
/// come from the Maxio: configuration section (user-secrets or Maxio__* environment variables).
/// </summary>
[TestClass]
public class SubscriptionBillingTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<(string Handle, int PlanId)> NewPlan(HttpClient admin, decimal price)
    {
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test plan " + Guid.NewGuid().ToString("N")[..10], monthlyPrice = price, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var json = await Json(response);
        return (json.GetProperty("handle").GetString()!, json.GetProperty("planId").GetInt32());
    }

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task PlanNeedsABrandOfTheCatalog()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "No brand", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var first = await NewPlan(admin, 5m);
        var second = await NewPlan(admin, 7.5m);

        // plans are listed
        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetProperty("plans").GetRawText(), first.Handle);

        // subscribe; an unknown plan is refused; the same plan twice is refused
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = first.Handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = first.Handle })).StatusCode);

        // a second plan at the same time
        Assert.AreEqual(HttpStatusCode.Created, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = second.Handle })).StatusCode);

        // page: the plan was just invoiced, so the shopper still owes money
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

        // other people's subscriptions do not exist for this caller
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        var paused = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual("on_hold", (await Json(paused)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var resumed = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await Json(resumed)).GetProperty("state").GetString());

        // switch, cancel, switch while cancelled, restart
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = second.Handle }));
        Assert.AreEqual(second.Handle, switched.GetProperty("planHandle").GetString());
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switchedBack = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = first.Handle }));
        Assert.AreEqual(first.Handle, switchedBack.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        // next billing date (staff)
        var date = DateTime.UtcNow.AddDays(45).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // usage: a bad date is a 400, a good one an answer (the sandbox has no metered component to report)
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=" + DateTime.UtcNow.ToString("yyyy-MM-dd"));
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
    }
}
