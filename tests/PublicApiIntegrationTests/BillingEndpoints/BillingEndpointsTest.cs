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
/// These tests talk to the real Maxio sandbox (credentials come from the Maxio: user-secrets of the PublicApi project).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Staff => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<(string Handle, int Id)> NewPlanAsync(string label, decimal price)
    {
        var name = $"IT {label} {Guid.NewGuid():N}"[..28];
        var response = await Staff.PostAsJsonAsync("/api/admin/plans", new { name, monthlyPrice = price, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var plan = await Json(response);
        Assert.AreEqual(".NET", plan.GetProperty("brand").GetString());
        return (plan.GetProperty("handle").GetString()!, plan.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Shopper;
        var plan = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 2 });
        var currency = await shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        var billing = await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, plan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, currency.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task PlanNeedsABrandFromTheCatalog()
    {
        var response = await Staff.PostAsJsonAsync("/api/admin/plans", new { name = "No brand", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnofferedPlanIsRefused()
    {
        var response = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionLivesThroughItsWholeLifecycle()
    {
        var (handleA, _) = await NewPlanAsync("A", 9.99m);
        var (handleB, _) = await NewPlanAsync("B", 4m);

        var plans = await Json(await Shopper.GetAsync("/api/plans"));
        StringAssert.Contains(plans.GetRawText(), handleA);

        var shopper = Shopper;
        var created = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Json(created);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a charged plan with no card leaves a balance owed");

        // the same plan twice is refused, another plan is fine
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA })).StatusCode);

        // somebody else's subscription does not exist for the caller
        Assert.AreEqual(HttpStatusCode.NotFound, (await Staff.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        var pause = await shopper.PostAsync($"/api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/pause", null)).StatusCode);

        var resume = await shopper.PostAsync($"/api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await Json(resume)).GetProperty("state").GetString());

        var cancel = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());

        // a cancelled subscription can still be switched
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switched)).GetProperty("planHandle").GetString());

        var restart = await shopper.PostAsync($"/api/subscriptions/{id}/restart", null);
        Assert.AreEqual("active", (await Json(restart)).GetProperty("state").GetString());

        // the staff-set billing date is the one Maxio schedules
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var next = await Staff.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        var shown = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        StringAssert.StartsWith(shown.GetProperty("nextBillingAt").GetString(), date);

        // usage: a well-formed day answers, a malformed one is a 400
        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=tomorrow")).StatusCode);
    }
}
