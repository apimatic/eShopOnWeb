using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the billing endpoints end to end against the real Maxio sandbox named by the Maxio:* settings.
/// Nothing is stubbed; every run creates its own plan and subscription.
/// </summary>
[TestClass]
public class SubscriptionFlowTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task ShopperCanSubscribeAndManageASubscription()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff create two plans; a shopper may not
        var denied = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "Nope " + suffix, monthlyPrice = 5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        var planA = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = "It A " + suffix, monthlyPrice = 5, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = "It B " + suffix, monthlyPrice = 7.5, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        var unknownBrand = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Bad " + suffix, monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownBrand.StatusCode);

        // the plans appear in the list
        var plans = await Json(await shopper.GetAsync("/api/plans"), HttpStatusCode.OK);
        StringAssert.Contains(plans.GetRawText(), handleA);

        // subscribe, and the same plan again is refused
        var sub = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a fresh paid plan is owed");
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + suffix })).StatusCode);

        // another shopper cannot see it
        var other = await admin.GetAsync($"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // switch while active, cancel, switch while cancelled, restart
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        var switchedBack = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, switchedBack.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.IsFalse(restarted.GetProperty("paid").GetBoolean(), "restart keeps what was owed");

        // usage needs a real date
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={today}"), HttpStatusCode.OK);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        StringAssert.StartsWith(billed.GetProperty("currentPeriodEndsAt").GetString(), date);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date })).StatusCode);

        // a currency the site has not enabled is refused with a reason
        var planId = planA.GetProperty("planId").GetInt32();
        var currency = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 10 });
        Assert.IsTrue((int)currency.StatusCode is >= 400 and < 500, await currency.Content.ReadAsStringAsync());

        // cleanup: leave nothing running
        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }
}
