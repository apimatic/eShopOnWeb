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
/// Drives the billing endpoints against the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// i.e. user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return string.IsNullOrEmpty(body) ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task ShopperAndStaffFlowAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];

        // staff add plans; a shopper may not; an unknown brand is refused
        var planA = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = name + " A", monthlyPrice = 9.5, brand = ".NET" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = name + " B", monthlyPrice = 15, brand = "Azure" }), HttpStatusCode.Created);
        Assert.AreEqual(950, planA.GetProperty("priceInCents").GetInt64());
        var handleA = planA.GetProperty("handle").GetString();
        var handleB = planB.GetProperty("handle").GetString();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" })).StatusCode);
        Assert.AreEqual((HttpStatusCode)422, (await admin.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand" })).StatusCode);

        // the plan list is the provider's own list, so the new plan is in it
        var plans = await Json(await shopper.GetAsync("/api/plans"), HttpStatusCode.OK);
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        // subscribe (several plans at once); the provider refuses an unknown handle
        var sub = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var other = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(sub.GetProperty("id").GetInt32(), other.GetProperty("id").GetInt32());
        Assert.AreEqual((HttpStatusCode)422, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-handle" })).StatusCode);
        var id = sub.GetProperty("id").GetInt32();

        // page: owed money -> paid false; someone else's view is a 404
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // pause / resume / cancel / switch while cancelled / restart
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // usage for one day: shape is checked, a malformed date is refused
        await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2026-12-09"), HttpStatusCode.OK);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date; a shopper may not
        var next = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2027-03-15" }), HttpStatusCode.OK);
        Assert.AreEqual(2027, next.GetProperty("currentPeriodEndsAt").GetDateTimeOffset().Year);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2027-03-15" })).StatusCode);

        // a currency the site does not define is the provider's refusal, relayed as a 4xx
        var planId = planA.GetProperty("id").GetInt32();
        var refused = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 10 });
        Assert.IsTrue((int)refused.StatusCode is >= 400 and < 500, refused.StatusCode.ToString());
    }
}
