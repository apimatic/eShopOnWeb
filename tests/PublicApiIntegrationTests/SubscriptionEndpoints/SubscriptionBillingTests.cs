using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests against the Maxio sandbox (credentials from the Maxio settings; nothing is stubbed).
/// </summary>
[TestClass]
public class SubscriptionBillingTests
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> NewPlan(string label, decimal price)
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("/api/admin/plans",
            new { name = $"Test {label} {Guid.NewGuid():N}".Substring(0, 30), monthlyPrice = price, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlans()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await Json(response)).GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminRoutesAreForStaffOnly()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var created = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, created.StatusCode);
        var date = await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Whatever", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeThenPauseResumeCancelRestartSwitch()
    {
        var planA = await NewPlan("A", 5m);
        var planB = await NewPlan("B", 7.5m);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());

        var subscribed = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode, await subscribed.Content.ReadAsStringAsync());
        var sub = await Json(subscribed);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(planA, sub.GetProperty("planHandle").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "the shopper owes the first invoice");

        // A second request for the same plan is a repeat: the live subscription is the answer.
        var again = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Json(again)).GetProperty("subscriptionId").GetInt32());

        // Several plans at once.
        var other = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.Created, other.StatusCode);
        Assert.AreNotEqual(id, (await Json(other)).GetProperty("subscriptionId").GetInt32());

        var get = await shopper.GetAsync($"/api/subscriptions/{id}");
        Assert.AreEqual("active", (await Json(get)).GetProperty("state").GetString());

        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // Switching a cancelled subscription puts the shopper on the new plan, active.
        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        var unknown = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotSeeSomeoneElsesSubscription()
    {
        var plan = await NewPlan("Own", 4m);
        var sub = await Json(await As(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("/api/subscriptions", new { planHandle = plan }));
        var id = sub.GetProperty("subscriptionId").GetInt32();

        var stranger = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/subscriptions/{id}/cancel", null)).StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var plan = await NewPlan("Use", 3m);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var id = (await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = plan }))).GetProperty("subscriptionId").GetInt32();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);
        var ok = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
    }

    [TestMethod]
    public async Task StaffSetTheNextBillingDate()
    {
        var plan = await NewPlan("Bill", 6m);
        var id = (await Json(await As(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("/api/subscriptions", new { planHandle = plan })))
            .GetProperty("subscriptionId").GetInt32();
        var admin = As(ApiTokenHelper.GetAdminUserToken());

        var target = DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd");
        var set = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = target });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());

        var shown = await Json(await As(ApiTokenHelper.GetNormalUserToken()).GetAsync($"/api/subscriptions/{id}"));
        Assert.IsTrue(shown.GetProperty("nextBillingAt").GetString()!.StartsWith(target));

        var past = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual((HttpStatusCode)422, past.StatusCode);
    }
}
