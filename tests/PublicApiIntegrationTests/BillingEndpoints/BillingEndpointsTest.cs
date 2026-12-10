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
/// Runs against the real Maxio sandbox (credentials come from user-secrets keys Maxio:ApiKey,
/// Maxio:Subdomain, Maxio:Environment). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper(string name) => ClientFor(ApiTokenHelper.GetUserToken(name));
    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());
    private static string NewShopperName() => "shopper-" + Guid.NewGuid().ToString("N")[..10] + "@example.com";

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<(string Handle, int Id)> CreatePlan(string? name = null)
    {
        name ??= "Test plan " + Guid.NewGuid().ToString("N")[..8];
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name, price = 12.50m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var j = await Json(r);
        Assert.AreEqual(1, j.GetProperty("brandId").GetInt32());
        Assert.AreEqual(1250, j.GetProperty("priceInCents").GetInt64());
        return (j.GetProperty("handle").GetString()!, j.GetProperty("id").GetInt32());
    }

    private static async Task<int> Subscribe(HttpClient shopper, string handle)
    {
        var r = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task StaffEndpointsRejectShoppersAndAnonymous()
    {
        var shopper = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/plans")).StatusCode);
    }

    [TestMethod]
    public async Task PlanCreationValidatesBrandAndPrice()
    {
        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 5, brandId = 9999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", price = -1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "", price = 1, brandId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task PlansListContainsNewPlanAndSubscribeRejectsUnknownPlan()
    {
        var (handle, _) = await CreatePlan();
        var shopper = Shopper(NewShopperName());
        var list = await Json(await shopper.GetAsync("api/plans"));
        var found = false;
        foreach (var p in list.GetProperty("plans").EnumerateArray())
            if (p.GetProperty("handle").GetString() == handle) found = true;
        Assert.IsTrue(found, "new plan is listed");

        var bad = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, bad.StatusCode);
        var missing = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAndOwnership()
    {
        var (planA, _) = await CreatePlan();
        var (planB, _) = await CreatePlan();
        var name = NewShopperName();
        var shopper = Shopper(name);

        // several subscriptions at once
        var id = await Subscribe(shopper, planA);
        var id2 = await Subscribe(shopper, planB);
        Assert.AreNotEqual(id, id2);

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(planA, page.GetProperty("planHandle").GetString());
        Assert.IsTrue(page.GetProperty("paid").ValueKind is JsonValueKind.True or JsonValueKind.False);

        // another shopper cannot see it
        var other = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.IsTrue(pause.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, await pause.Content.ReadAsStringAsync());
        if (pause.StatusCode == HttpStatusCode.OK)
        {
            Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
            var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
            Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        // cancel / restart
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // switch a canceled subscription to another plan
        var (planC, _) = await CreatePlan();
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planC });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(planC, (await Json(sw)).GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planC })).StatusCode);

        // switch an active subscription
        var sw2 = await shopper.PostAsJsonAsync($"api/subscriptions/{id2}/switch", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.OK, sw2.StatusCode, await sw2.Content.ReadAsStringAsync());
        Assert.AreEqual(planA, (await Json(sw2)).GetProperty("planHandle").GetString());

        // restart the canceled one
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.IsTrue(restart.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, await restart.Content.ReadAsStringAsync());

        // usage: valid and invalid dates
        var usage = await shopper.GetAsync($"api/subscriptions/{id2}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id2}/usage?date=not-a-date")).StatusCode);

        // staff: next billing date
        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id2}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
        var target = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id2}/next-billing-date", new { date = target });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        Assert.AreEqual(target, (await Json(nb)).GetProperty("nextBillingDate").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("api/admin/subscriptions/999999999/next-billing-date", new { date = target })).StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceRejectsCurrenciesTheSiteDoesNotHave()
    {
        var (_, planId) = await CreatePlan();
        var r = await Admin().PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 10 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin().PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "", price = 10 })).StatusCode);
    }
}
