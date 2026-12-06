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
/// Runs against the Maxio sandbox (credentials come from the Maxio: configuration section / user-secrets).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRejectShoppers()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task RejectsBadInput()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 99999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/subscriptions/1/usage?date=nope")).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var a = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {stamp}", monthlyPrice = 9.99, brandId = 1 }));
        var b = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test B {stamp}", monthlyPrice = 5, brandId = 2 }));
        var handleA = a.GetProperty("handle").GetString();
        var handleB = b.GetProperty("handle").GetString();

        var plans = await Json(await shopper.GetAsync("/api/plans"));
        StringAssert.Contains(plans.GetRawText(), handleA);

        // Several plans at once.
        var subA = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }));
        var subB = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB }));
        var idA = subA.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, subB.GetProperty("id").GetInt32());

        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{idA}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // an invoice is outstanding

        // Not the caller's subscription.
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{idA}")).StatusCode);

        // Resume without a pause is refused.
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{idA}/resume", null)).StatusCode);

        var paused = await Json(await shopper.PostAsync($"/api/subscriptions/{idA}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"/api/subscriptions/{idA}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        var cancelled = await Json(await shopper.PostAsync($"/api/subscriptions/{idA}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());

        // Switching a cancelled subscription puts it on the new plan.
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{idA}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("plan").GetProperty("handle").GetString());

        var restarted = await Json(await shopper.PostAsync($"/api/subscriptions/{idA}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        var nextDate = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{idA}/next-billing-date", new { date = nextDate }));
        StringAssert.StartsWith(billed.GetProperty("nextBillingAt").GetString(), nextDate);

        var usage = await Json(await shopper.GetAsync($"/api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"));
        Assert.AreEqual(idA, usage.GetProperty("subscriptionId").GetInt32());
    }
}
