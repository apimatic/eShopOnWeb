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
/// Drives the billing endpoints against the real Maxio sandbox (credentials come from user-secrets / environment,
/// via the Maxio: configuration section). Nothing is stubbed.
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

    private static string NewShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromMaxio()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await Json(response)).GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminCannotCreateAPlanForAnUnknownBrand()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brand = "Definitely Not A Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscriptionLifecycle()
    {
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Lifecycle " + Guid.NewGuid().ToString("N")[..6], monthlyPrice = 12.5, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var handle = (await Json(created)).GetProperty("handle").GetString();

        var me = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var other = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));

        var sub = await me.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode);
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        var page = await me.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.IsTrue((await Json(page)).TryGetProperty("paid", out _));

        // another shopper cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        Assert.AreEqual("on_hold", (await Json(await me.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await me.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await me.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        Assert.AreEqual("canceled", (await Json(await me.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await me.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // switching a cancelled subscription puts the shopper on the new plan
        await me.PostAsync($"api/subscriptions/{id}/cancel", null);
        var plans = await Json(await me.GetAsync("api/plans"));
        string? target = null;
        foreach (var p in plans.GetProperty("plans").EnumerateArray())
            if (p.GetProperty("handle").GetString() is { Length: > 0 } h && h != handle) { target = h; break; }
        Assert.IsNotNull(target);
        var switched = await Json(await me.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = target }));
        Assert.AreEqual(target, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await me.GetAsync($"api/subscriptions/{id}/usage?date=not-a-date")).StatusCode);
        var usage = await me.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-01");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // staff set the next billing date
        var next = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var set = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefused()
    {
        var me = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await me.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await me.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
    }
}
