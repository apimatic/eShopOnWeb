using System.Linq;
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
/// Runs against the real Maxio sandbox site (nothing is stubbed). The Maxio settings come from user-secrets
/// (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment) or Maxio__* environment variables, never from the repo.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r, HttpStatusCode expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, r.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    [TestMethod]
    public async Task AnonymousCallersAreRefused()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task BrandMustBeInTheShopCatalog()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.50, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 20, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        // a duplicate plan is refused
        var dup = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.50, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        // the shopper sees them
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = string.Join(",", plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()));
        StringAssert.Contains(handles, handleA);
        StringAssert.Contains(handles, handleB);

        // an unknown plan is refused
        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // subscribe without card details
        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsTrue(sub.TryGetProperty("paid", out _));

        // same plan twice is refused, a second plan is fine
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
        var subB = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, subB.GetProperty("id").GetInt32());

        // another shopper cannot see it
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // read
        var read = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(handleA, read.GetProperty("planHandle").GetString());

        // pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // cancel / restart
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        Assert.IsFalse(cancelled.GetProperty("paid").GetBoolean() && cancelled.GetProperty("balanceInCents").GetInt64() > 0);

        // switch while cancelled: ends up active on the new plan
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        // switch back while active
        var back = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, back.GetProperty("planHandle").GetString());

        // restart of a running subscription is refused
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);
        await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        // usage: valid and invalid dates
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}"), HttpStatusCode.OK);
        Assert.AreEqual(today, usage.GetProperty("date").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // next billing date
        var newDate = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var next = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = newDate }), HttpStatusCode.OK);
        StringAssert.StartsWith(next.GetProperty("nextBillingDate").GetString(), newDate);
        var afterRead = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        StringAssert.StartsWith(afterRead.GetProperty("nextBillingDate").GetString(), newDate);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // currency price (refused when the site has no such currency, accepted when it has)
        var planId = planA.GetProperty("id").GetInt32();
        var bad = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 10 });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}
