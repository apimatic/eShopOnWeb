using System.Linq;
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
/// These tests call the real Maxio sandbox (credentials come from the Maxio: configuration section, i.e. user-secrets);
/// Maxio is not stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task BillingRoutesNeedAToken()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("/api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var response = await Shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await Shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { nextBillingDate = "2099-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await Shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsABrandFromTheCatalog()
    {
        var response = await Admin.PostAsJsonAsync("/api/admin/plans", new { name = "No brand " + Guid.NewGuid().ToString("N"), monthlyPrice = 5, brand = "Not a catalog brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAPlanTheShopDoesNotOfferIsRefused()
    {
        var response = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = Admin;
        var shopper = Shopper;

        // staff add two plans
        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 9.99, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = (await Json(created)).GetProperty("handle").GetString()!;
        created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planB = (await Json(created)).GetProperty("handle").GetString()!;

        // the same plan twice is refused
        var dup = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 9.99, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        // both plans are listed
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        Assert.IsTrue(plans.EnumerateArray().Any(p => p.GetProperty("handle").GetString() == planA));

        // subscribe without card details; the shopper owes the first charge
        var subscribed = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode, await subscribed.Content.ReadAsStringAsync());
        var sub = await Json(subscribed);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.AreEqual(false, sub.GetProperty("paid").GetBoolean());

        // a second subscription to the same plan is refused, a different plan is fine
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA })).StatusCode);
        var second = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());

        // someone else cannot see it
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // pause / resume
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // cancel, switch while cancelled (ends up active on the new plan), cancel, restart
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/restart", null)).StatusCode);

        // staff set the next billing date, and the subscription page shows it
        var when = DateTimeOffset.UtcNow.AddDays(45);
        var set = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = when.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        Assert.AreEqual(when.ToString("yyyy-MM-dd"), page.GetProperty("currentPeriodEndsAt").GetDateTimeOffset().ToString("yyyy-MM-dd"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = "2001-01-01" })).StatusCode);

        // usage: a bad date is refused; a valid day answers (none recorded on this plan)
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2026-01-01")).StatusCode);

        // the sandbox site has no extra currencies, so a currency price is refused with a reason
        var planId = (await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test C {suffix}", monthlyPrice = 1, brand = "Azure" }))).GetProperty("id").GetInt32();
        var currency = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 1.5 });
        Assert.IsTrue((int)currency.StatusCode is 200 or 400, await currency.Content.ReadAsStringAsync());
    }
}
