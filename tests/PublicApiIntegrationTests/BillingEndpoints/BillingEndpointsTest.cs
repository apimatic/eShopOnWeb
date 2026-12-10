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
/// End-to-end tests of the billing endpoints. They call the real Maxio sandbox configured through the
/// Maxio: settings (user-secrets / environment); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper(string user) => ClientFor(ApiTokenHelper.CreateToken(user, new string[] { }));

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string> Reason(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await Json(response, expected);
        return body.GetProperty("Message").GetString() ?? "";
    }

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var anon = ClientFor(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/subscriptions/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRejectShoppers()
    {
        var shopper = Shopper("someone@example.com");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task AnswersWithAReasonWhenTheAppCannotCarryOutARequest()
    {
        var admin = Admin();
        StringAssert.Contains(await Reason(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan " + Guid.NewGuid().ToString("N")[..6], monthlyPrice = 5, brand = "No such brand" }), HttpStatusCode.UnprocessableEntity), "brand");
        StringAssert.Contains(await Reason(await admin.PostAsJsonAsync("api/admin/plans", new { name = "", monthlyPrice = 5, brand = "Azure" }), HttpStatusCode.BadRequest), "name");
        StringAssert.Contains(await Reason(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Cheap", monthlyPrice = 1.234, brand = "Azure" }), HttpStatusCode.BadRequest), "price");

        var shopper = Shopper($"shopper-{Guid.NewGuid():N}@example.com");
        StringAssert.Contains(await Reason(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") }), HttpStatusCode.NotFound), "plan");
        await Reason(await shopper.GetAsync("api/subscriptions/999999999"), HttpStatusCode.NotFound);
        await Reason(await shopper.GetAsync("api/subscriptions/999999999/usage?date=2024-01-01"), HttpStatusCode.NotFound);
        await Reason(await admin.PutAsJsonAsync("api/admin/subscriptions/999999999/next-billing-date", new { date = "2099-01-01" }), HttpStatusCode.NotFound);
        await Reason(await admin.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2001-01-01" }), HttpStatusCode.BadRequest);
        await Reason(await admin.PostAsJsonAsync("api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 5 }), HttpStatusCode.NotFound);
        await Reason(await admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EURO", price = 5 }), HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstTheSandbox()
    {
        var admin = Admin();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // Staff add two plans under catalog brands.
        var plan1 = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan A {suffix}", monthlyPrice = 12.5, brand = "Azure" }), HttpStatusCode.Created);
        var plan2 = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan B {suffix}", monthlyPrice = 20, brand = ".NET" }), HttpStatusCode.Created);
        var handle1 = plan1.GetProperty("handle").GetString()!;
        var handle2 = plan2.GetProperty("handle").GetString()!;
        Assert.AreEqual("Azure", plan1.GetProperty("brand").GetString());
        Assert.AreEqual(12.5m, plan1.GetProperty("price").GetDecimal());

        // Same plan name again: a duplicate.
        await Reason(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan A {suffix}", monthlyPrice = 12.5, brand = "Azure" }), HttpStatusCode.Conflict);

        var user = $"shopper-{suffix}@example.com";
        var shopper = Shopper(user);

        // Plans list contains both.
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = new System.Collections.Generic.List<string>();
        foreach (var p in plans.GetProperty("plans").EnumerateArray()) handles.Add(p.GetProperty("handle").GetString()!);
        CollectionAssert.IsSubsetOf(new[] { handle1, handle2 }, handles);

        // Subscribe, no card.
        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle1 }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(handle1, sub.GetProperty("planHandle").GetString());
        // An invoice for the plan is open and nothing has been paid: the shopper owes money.
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), sub.ToString());

        // The sandbox site has no other currency configured, so pricing in one is refused with a reason.
        StringAssert.Contains(await Reason(await admin.PostAsJsonAsync($"api/admin/plans/{plan1.GetProperty("id").GetInt32()}/currency-prices", new { currency = "EUR", price = 11 }), HttpStatusCode.UnprocessableEntity), "currency");

        // Several plans at once.
        var second = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle2 }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, second.GetProperty("id").GetInt32());

        // Read it back; another shopper cannot see it.
        var read = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(id, read.GetProperty("id").GetInt32());
        await Reason(await Shopper($"other-{suffix}@example.com").GetAsync($"api/subscriptions/{id}"), HttpStatusCode.NotFound);
        await Reason(await Shopper($"other-{suffix}@example.com").PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.NotFound);

        // Usage for a day (no metered components on these plans).
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2024-05-01"), HttpStatusCode.OK);
        Assert.AreEqual("2024-05-01", usage.GetProperty("date").GetString());
        await Reason(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=05/01/2024"), HttpStatusCode.BadRequest);

        // Pause and resume.
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        await Reason(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.Conflict);
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());
        await Reason(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.Conflict);

        // Switch while active.
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle2 }), HttpStatusCode.OK);
        Assert.AreEqual(handle2, switched.GetProperty("planHandle").GetString());
        await Reason(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle2 }), HttpStatusCode.Conflict);

        // Cancel, then switch the cancelled subscription, then restart it.
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        await Reason(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.Conflict);
        var switchedCancelled = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle1 }), HttpStatusCode.OK);
        Assert.AreEqual(handle1, switchedCancelled.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());
        await Reason(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.Conflict);

        // Staff set the next billing date.
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billing = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        Assert.AreEqual(date, billing.GetProperty("nextBillingDate").GetString());
        var after = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.IsTrue(after.GetProperty("currentPeriodEndsAt").GetString()!.StartsWith(date), after.ToString());
    }
}
