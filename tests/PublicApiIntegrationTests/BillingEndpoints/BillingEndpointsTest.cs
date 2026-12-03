using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end against the real Maxio sandbox (credentials come from the Maxio:* configuration, supplied in
/// the test process from the MAXIO_* environment variables). Nothing is stubbed.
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

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    private static string? Message(JsonElement error) =>
        error.EnumerateObject().First(p => string.Equals(p.Name, "message", StringComparison.OrdinalIgnoreCase)).Value.GetString();

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r1 = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        var r2 = await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        var r3 = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r1.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, r2.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, r3.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" });
        var json = await Json(response, HttpStatusCode.BadRequest);
        StringAssert.Contains(Message(json), "not a brand");
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetTokenFor("shopper-" + Guid.NewGuid().ToString("N")[..10] + "@example.com"));
        var stranger = Client(ApiTokenHelper.GetTokenFor("stranger-" + Guid.NewGuid().ToString("N")[..10] + "@example.com"));
        var run = Guid.NewGuid().ToString("N")[..8];

        // 8. staff add two plans
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {run}", monthlyPrice = 12.50m, brand = ".NET" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {run}", monthlyPrice = 20m, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("plan").GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("plan").GetProperty("handle").GetString()!;
        var planAId = planA.GetProperty("plan").GetProperty("id").GetInt32();
        Assert.AreEqual(12.5m, planA.GetProperty("plan").GetProperty("monthlyPrice").GetDecimal());

        // a duplicate plan is refused with a reason
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {run}", monthlyPrice = 12.50m, brand = ".NET" }), HttpStatusCode.Conflict);

        // 1. shopper lists plans
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // 2. subscribe (no card details); an unknown plan is refused; several plans at once
        await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" }), HttpStatusCode.BadRequest);
        var created = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = created.GetProperty("subscription").GetProperty("id").GetInt32();
        var other = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, other.GetProperty("subscription").GetProperty("id").GetInt32());

        // 3. the page carries paid
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        var paid = page.GetProperty("subscription").GetProperty("paid").ValueKind;
        Assert.IsTrue(paid == JsonValueKind.True || paid == JsonValueKind.False, "paid must be a boolean");

        // ownership: another shopper gets 404 on every route
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-01")).StatusCode);

        // 4. pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("subscription").GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("subscription").GetProperty("state").GetString());

        // restart is refused while the subscription is not canceled
        await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.Conflict);

        // 5. cancel
        var canceled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", canceled.GetProperty("subscription").GetProperty("state").GetString());

        // 6. switch a canceled subscription: it ends up on the new plan
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("subscription").GetProperty("planHandle").GetString());
        await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.Conflict);

        // 5. restart a canceled one
        var current = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        if (current.GetProperty("subscription").GetProperty("state").GetString() == "canceled")
        {
            var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
            Assert.AreNotEqual("canceled", restarted.GetProperty("subscription").GetProperty("state").GetString());
        }

        // 6. switch an active one back
        var back = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, back.GetProperty("subscription").GetProperty("planHandle").GetString());

        // 7. usage for a day
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15"), HttpStatusCode.OK);
        Assert.AreEqual("2026-01-15", usage.GetProperty("date").GetString());
        await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30"), HttpStatusCode.BadRequest);
        await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage"), HttpStatusCode.BadRequest);

        // 10. next billing date
        var target = DateTime.UtcNow.Date.AddDays(45);
        var nbd = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") }), HttpStatusCode.OK);
        Assert.AreEqual(target, nbd.GetProperty("subscription").GetProperty("currentPeriodEndsAt").GetDateTimeOffset().UtcDateTime.Date);
        await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" }), HttpStatusCode.BadRequest);
        await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "not-a-date" }), HttpStatusCode.BadRequest);
        await Json(await admin.PutAsJsonAsync("api/admin/subscriptions/999999999/next-billing-date", new { date = target.ToString("yyyy-MM-dd") }), HttpStatusCode.NotFound);

        // 9. a currency the site does not price in is refused with a reason
        var refused = await Json(await admin.PostAsJsonAsync($"api/admin/plans/{planAId}/currency-prices", new { currency = "XXX", price = 10 }), HttpStatusCode.BadRequest);
        StringAssert.Contains(Message(refused), "currency");
    }
}
