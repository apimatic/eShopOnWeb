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
/// These run against the real Maxio sandbox (credentials come from the app's user-secrets / environment);
/// nothing about Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRejectShoppers()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { })).StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRejectsUnknownBrand()
    {
        var c = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await c.PostAsJsonAsync("api/admin/plans", new { name = "No brand plan", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task UsageRejectsBadDate()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.GetAsync("api/subscriptions/1/usage?date=not-a-date");
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotSeeSomeoneElsesSubscription()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + suffix, monthlyPrice = 4.5, brandId = 1 }));
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + suffix, monthlyPrice = 9, brandId = 2 }));
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        var listed = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(listed.GetRawText(), handleA);

        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }));
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean()); // an unpaid invoice is outstanding

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"));
        Assert.AreEqual(id, usage.GetProperty("subscriptionId").GetInt32());

        var nbd = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = DateTime.UtcNow.AddMonths(2).ToString("yyyy-MM-dd") }));
        StringAssert.StartsWith(nbd.GetProperty("currentPeriodEndsAt").GetString(), DateTime.UtcNow.AddMonths(2).ToString("yyyy-MM-dd"));
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.IsTrue(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
