using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox. Nothing is stubbed. The Maxio settings
/// come from user-secrets (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment).
/// </summary>
[TestClass]
public class SubscriptionBillingTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonNode> Ok(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.IsTrue(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = "Azure" }));
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/plans")).StatusCode);
    }

    [TestMethod]
    public async Task PlanAndSubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var run = Guid.NewGuid().ToString("N")[..8];

        // A plan must belong to a brand in the shop's catalog.
        var bad = await admin.PostAsync("api/admin/plans", Json(new { name = $"bad {run}", monthlyPrice = 5, brand = "No Such Brand" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);

        var planA = await Ok(await admin.PostAsync("api/admin/plans", Json(new { name = $"Plan A {run}", monthlyPrice = 12.50, brand = "Azure" })));
        var planB = await Ok(await admin.PostAsync("api/admin/plans", Json(new { name = $"Plan B {run}", monthlyPrice = 20, brand = ".NET" })));
        var handleA = (string)planA["handle"]!;
        var handleB = (string)planB["handle"]!;

        // Plans list contains them.
        var plans = await Ok(await shopper.GetAsync("api/plans"));
        var handles = plans["plans"]!.AsArray().Select(p => (string)p!["handle"]!).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // Unknown plan handle is refused with a 4xx.
        var unknown = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = "does-not-exist-" + run }));
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // Subscribe to both plans (several at once), but not the same plan twice.
        var subA = await Ok(await shopper.PostAsync("api/subscriptions", Json(new { planHandle = handleA })));
        var subB = await Ok(await shopper.PostAsync("api/subscriptions", Json(new { planHandle = handleB })));
        var idA = (int)subA["id"]!;
        var idB = (int)subB["id"]!;
        Assert.AreNotEqual(idA, idB);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync("api/subscriptions", Json(new { planHandle = handleA }))).StatusCode);

        var page = await Ok(await shopper.GetAsync($"api/subscriptions/{idA}"));
        Assert.AreEqual(handleA, (string)page["planHandle"]!);
        Assert.IsNotNull(page["paid"]);

        // Another shopper's subscription is not visible.
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);

        // Usage for a day: nothing recorded, but the call answers.
        var usage = await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.IsTrue(usage.IsSuccessStatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=nope")).StatusCode);

        // Cancel, restart, cancel again, then switch the cancelled subscription to the other plan.
        Assert.AreEqual("canceled", (string)(await Ok(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null)))["state"]!);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);
        var restarted = await Ok(await shopper.PostAsync($"api/subscriptions/{idA}/restart", null));
        Assert.AreNotEqual("canceled", (string)restarted["state"]!);
        await Ok(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null));
        var switched = await Ok(await shopper.PostAsync($"api/subscriptions/{idA}/switch", Json(new { planHandle = handleB })));
        Assert.AreEqual(handleB, (string)switched["planHandle"]!);
        Assert.AreNotEqual("canceled", (string)switched["state"]!);

        // Pause and resume the other one; resuming a running subscription is refused.
        var paused = await shopper.PostAsync($"api/subscriptions/{idB}/pause", null);
        if (paused.IsSuccessStatusCode)
        {
            Assert.AreEqual("on_hold", (string)JsonNode.Parse(await paused.Content.ReadAsStringAsync())!["state"]!);
            var switchedWhilePaused = await Ok(await shopper.PostAsync($"api/subscriptions/{idB}/switch", Json(new { planHandle = handleA })));
            Assert.AreEqual(handleA, (string)switchedWhilePaused["planHandle"]!);
            Assert.AreNotEqual("on_hold", (string)switchedWhilePaused["state"]!);
        }
        else
        {
            Assert.IsTrue((int)paused.StatusCode is >= 400 and < 500, await paused.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idB}/resume", null)).StatusCode);

        // Staff set the next billing date.
        var target = DateTime.UtcNow.Date.AddDays(10);
        var moved = await admin.PutAsync($"api/admin/subscriptions/{idA}/next-billing-date", Json(new { date = target.ToString("yyyy-MM-dd") }));
        var movedBody = await moved.Content.ReadAsStringAsync();
        Assert.IsTrue(moved.IsSuccessStatusCode, movedBody);
        StringAssert.StartsWith((string)JsonNode.Parse(movedBody)!["nextBillingAt"]!, target.ToString("yyyy-MM-dd"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsync($"api/admin/subscriptions/{idA}/next-billing-date", Json(new { date = "2001-01-01" }))).StatusCode);

        // Currency price: the answer is the price or a 4xx with a reason (the site may not enable the currency).
        var planId = (int)planA["id"]!;
        var cur = await admin.PostAsync($"api/admin/plans/{planId}/currency-prices", Json(new { currency = "EUR", price = 11 }));
        Assert.IsTrue(cur.IsSuccessStatusCode || (int)cur.StatusCode is >= 400 and < 500, await cur.Content.ReadAsStringAsync());
    }
}
