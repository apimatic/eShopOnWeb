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
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section / user-secrets).
/// Nothing is stubbed.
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
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForShoppers()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());

        // staff add two plans
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {stamp}", monthlyPrice = 9.5m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var planA = await Json(created);
        Assert.AreEqual(950, planA.GetProperty("priceInCents").GetInt64());
        var created2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {stamp}", monthlyPrice = 4m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created2.StatusCode);
        var handleA = planA.GetProperty("handle").GetString();
        var handleB = (await Json(created2)).GetProperty("handle").GetString();

        // shoppers see them
        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.ToString(), handleA);

        // subscribe (a handle not on offer is refused)
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode);
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        // subscription page
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // an unpaid first invoice is owed

        // somebody else's subscription looks like a missing one
        var other = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // usage for a day
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date
        var future = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billed = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = future });
        Assert.AreEqual(HttpStatusCode.OK, billed.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // cancel, switch while cancelled, restart
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceRefusalCarriesAReason()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var plans = await Json(await admin.GetAsync("api/plans"));
        var planId = plans.GetProperty("plans")[0].GetProperty("id").GetInt32();
        var response = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 10 });
        // 200 when the sandbox site has the currency enabled, otherwise a 4xx with Maxio's reason
        if (response.StatusCode != HttpStatusCode.OK)
        {
            Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
        }
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 10 })).StatusCode);
    }
}
