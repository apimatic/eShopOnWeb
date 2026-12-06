using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox site named by the Maxio:* settings (user-secrets). Nothing is stubbed.
/// Every run creates its own uniquely named plan.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage r)
        => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanCanBeCreatedSubscribedSwitchedPausedCancelledAndRestarted()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // a brand outside the shop's catalog is refused with a reason
        var badBrand = await admin.PostAsync("api/admin/plans", Json(new { name = $"T bad {suffix}", monthlyPrice = 5, brand = "NoSuchBrand" }));
        Assert.AreEqual((HttpStatusCode)422, badBrand.StatusCode);

        var a = await admin.PostAsync("api/admin/plans", Json(new { name = $"T A {suffix}", monthlyPrice = 12.5, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var handleA = (await Body(a)).GetProperty("handle").GetString()!;
        var b = await admin.PostAsync("api/admin/plans", Json(new { name = $"T B {suffix}", monthlyPrice = 20, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode, await b.Content.ReadAsStringAsync());
        var handleB = (await Body(b)).GetProperty("handle").GetString()!;

        // creating the same plan twice conflicts
        var dup = await admin.PostAsync("api/admin/plans", Json(new { name = $"T A {suffix}", monthlyPrice = 12.5, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        var plans = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
        StringAssert.Contains(await plans.Content.ReadAsStringAsync(), handleA);

        // not an offered plan
        var unknown = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan-" + suffix }));
        Assert.AreEqual((HttpStatusCode)422, unknown.StatusCode);

        var sub = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = handleA }));
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var subJson = await Body(sub);
        var id = subJson.GetProperty("id").GetInt32();
        Assert.IsFalse(subJson.GetProperty("paid").GetBoolean(), "a paid plan with an open invoice owes money");

        var again = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = handleA }));
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        // someone else's subscription looks absent
        var other = await admin.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var paused = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual("on_hold", (await Body(paused)).GetProperty("state").GetString());
        var pausedTwice = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.Conflict, pausedTwice.StatusCode);
        var resumed = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await Body(resumed)).GetProperty("state").GetString());

        var cancelled = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await Body(cancelled)).GetProperty("state").GetString());

        // switching a cancelled subscription puts it on the new plan
        var switched = await shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { newPlanHandle = handleB }));
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Body(switched)).GetProperty("planHandle").GetString());

        var restarted = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restarted.StatusCode, await restarted.Content.ReadAsStringAsync());
        Assert.AreEqual("active", (await Body(restarted)).GetProperty("state").GetString());

        // staff move the billing date; the subscriber's page shows it
        var date = DateTime.UtcNow.AddDays(45).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date }));
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id}"));
        StringAssert.StartsWith(page.GetProperty("nextBillingAt").GetString(), date);

        var past = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date = "2020-01-01" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, past.StatusCode);

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        var badDate = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
    }
}
