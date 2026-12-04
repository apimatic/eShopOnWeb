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
/// Runs against the real Maxio sandbox (settings from the MAXIO_* environment variables); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansNeedASignedInUser()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 5, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans
        var first = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", price = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var firstHandle = (await Json(first)).GetProperty("handle").GetString()!;
        var second = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", price = 6, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        var secondHandle = (await Json(second)).GetProperty("handle").GetString()!;

        // a shopper sees them
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetProperty("plans").ToString(), firstHandle);

        // subscribes without card details; a second subscribe to the same plan is refused
        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { handle = firstHandle });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode);
        var id = (await Json(subscribed)).GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { handle = firstHandle })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { handle = "no-such-plan" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);

        // she owes the first charge, so paid is false
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // somebody else cannot see it
        var other = Client(ApiTokenHelper.CreateToken("someone.else@microsoft.com", Array.Empty<string>()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // pause, resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // usage on a day, and a malformed date
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=15-01-2026")).StatusCode);

        // cancel, switch while cancelled, restart
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { handle = secondHandle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual(secondHandle, (await Json(switched)).GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        // staff set the next billing date
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var next = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
        StringAssert.StartsWith((await Json(next)).GetProperty("nextBillingAt").GetString(), date);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "soon" })).StatusCode);

        // cleanup
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task CurrencyPriceRefusalReachesTheCallerAs4xx()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var plans = await Json(await shopper.GetAsync("api/plans"));
        var planId = plans.GetProperty("plans")[0].GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EURO", price = 5 })).StatusCode);
        var response = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 5 });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, $"got {(int)response.StatusCode}");
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 5 })).StatusCode);
    }
}
