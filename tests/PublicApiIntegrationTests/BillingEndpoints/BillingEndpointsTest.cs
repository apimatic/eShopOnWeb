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
/// Runs against the real Maxio sandbox (credentials come from the Maxio: section, e.g. user-secrets); nothing is stubbed.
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

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansNeedASignedInCaller()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        var billing = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task RefusesAPlanWithABrandOutsideTheCatalog()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test Plan " + suffix, monthlyPrice = 12.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = await Json(created);
        var handle = plan.GetProperty("handle").GetString()!;

        var other2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Other Plan " + suffix, monthlyPrice = 20, brand = "SQL Server" });
        var handle2 = (await Json(other2)).GetProperty("handle").GetString()!;

        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetRawText(), handle);

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-offered" })).StatusCode);

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean(), "a new remittance subscription owes its first invoice");

        // another shopper cannot see it
        var asOther = await ShopperWithOtherIdentity().GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, asOther.StatusCode);

        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        // switch, including after a cancel: the shopper ends up active on the new plan
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle2 }));
        Assert.AreEqual(handle2, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-12-05");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        var next = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billed = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, billed.StatusCode, await billed.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

    }

    private static HttpClient ShopperWithOtherIdentity()
    {
        // the admin account is a different identity (a different Maxio customer reference) than the demo shopper
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }
}
