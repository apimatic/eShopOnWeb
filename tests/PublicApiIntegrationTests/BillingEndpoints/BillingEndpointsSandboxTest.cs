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
/// End-to-end tests against the Maxio sandbox (real calls, nothing stubbed). They need the
/// Maxio:ApiKey / Maxio:Subdomain / Maxio:Environment user-secrets to be set.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffPlanMustUseACatalogBrand()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRefused()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());

        // staff add two plans
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, price = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = await Json(created);
        var handle = plan.GetProperty("handle").GetString()!;
        Assert.AreEqual(450, plan.GetProperty("priceInCents").GetInt32());

        var other = await admin.PostAsJsonAsync("api/admin/plans", new { name = name + " B", price = 9, brand = ".NET" });
        var otherHandle = (await Json(other)).GetProperty("handle").GetString()!;

        // the shopper sees them in the plan list
        var list = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(list.GetRawText(), handle);

        // subscribe without card details
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean(), "an unpaid signup invoice is still owed");

        // somebody else's subscription is not found
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // cancel, switch the cancelled subscription, cancel again and restart
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = otherHandle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var onNew = await Json(switched);
        Assert.AreEqual(otherHandle, onNew.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", onNew.GetProperty("state").GetString());
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        // usage on a day with nothing metered
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-12-04");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);

        // staff set the next billing date
        var target = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = target });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(moved)).GetProperty("nextBillingAt").GetString(), target);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
