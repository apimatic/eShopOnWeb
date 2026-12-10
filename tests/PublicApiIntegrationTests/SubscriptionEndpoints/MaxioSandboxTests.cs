using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox site (credentials come from the Maxio: configuration
/// section, i.e. user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class MaxioSandboxTests
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task Unauthenticated_and_non_admin_callers_are_refused()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task Staff_validation_answers_4xx_with_a_reason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.IsTrue((await Json(r)).GetProperty("error").GetString()!.Contains("brand"));

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/subscriptions/1/usage?date=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan-" + Guid.NewGuid().ToString("N") })).StatusCode);
    }

    [TestMethod]
    public async Task Plan_and_subscription_lifecycle_against_the_sandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        // 8. staff add plans (a priced one and a free one)
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + tag, monthlyPrice = 12.50m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = await Json(created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var created2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + tag, monthlyPrice = 0m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created2.StatusCode, await created2.Content.ReadAsStringAsync());
        var handleB = (await Json(created2)).GetProperty("handle").GetString()!;

        // 1. the shopper lists plans
        var plans = await Json(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("complete").GetBoolean());
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // 2. subscribe without card details; several plans at once; the same plan twice is refused
        var subA = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, subA.StatusCode, await subA.Content.ReadAsStringAsync());
        var idA = (await Json(subA)).GetProperty("id").GetInt32();
        var subB = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, subB.StatusCode, await subB.Content.ReadAsStringAsync());
        var idB = (await Json(subB)).GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);

        // 3. subscription page: free plan owes nothing; `paid` agrees with the balance
        var pageB = await Json(await shopper.GetAsync($"api/subscriptions/{idB}"));
        Assert.IsTrue(pageB.GetProperty("paid").GetBoolean());
        var pageA = await Json(await shopper.GetAsync($"api/subscriptions/{idA}"));
        Assert.AreEqual(pageA.GetProperty("balanceInCents").GetInt64() <= 0, pageA.GetProperty("paid").GetBoolean());

        // someone else's subscription is not visible
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);

        // 4. pause and resume (Maxio may refuse a hold close to the renewal date: then a 4xx with a reason)
        var pause = await shopper.PostAsync($"api/subscriptions/{idB}/pause", null);
        if (pause.StatusCode == HttpStatusCode.OK)
        {
            Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
            var resume = await shopper.PostAsync($"api/subscriptions/{idB}/resume", null);
            Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        }
        else
        {
            Assert.IsTrue((int)pause.StatusCode is >= 400 and < 500, await pause.Content.ReadAsStringAsync());
            Assert.IsTrue((await Json(pause)).TryGetProperty("error", out _));
        }

        // 7. usage for a day (no usage recorded: zero, not an error)
        var usage = await shopper.GetAsync($"api/subscriptions/{idB}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // 10. staff move the next billing date
        var when = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = when });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // 5 + 6. cancel, switch while cancelled (lands on the new plan, active), cancel again, restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null)).StatusCode);

        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{idB}/switch", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        var switched = await Json(sw);
        Assert.AreEqual(handleA, switched.GetProperty("planHandle").GetString());
        Assert.AreNotEqual("canceled", switched.GetProperty("state").GetString());

        var cancel2 = await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel2.StatusCode, await cancel2.Content.ReadAsStringAsync());
        var restart = await shopper.PostAsync($"api/subscriptions/{idB}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        Assert.AreNotEqual("canceled", (await Json(restart)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idB}/restart", null)).StatusCode);

        // tidy up so the sandbox stays small
        await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null);
        await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null);
    }

    [TestMethod]
    public async Task Currency_price_is_set_on_a_plan_or_refused_with_a_reason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test Cur " + tag, monthlyPrice = 20m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planId = (await Json(created)).GetProperty("id").GetInt32();

        var bad = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 5 });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await admin.PostAsJsonAsync("api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 5 })).StatusCode);

        var ok = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 18.5 });
        // The sandbox site must have EUR configured for the success path; otherwise a 400 names the problem.
        if (ok.StatusCode == HttpStatusCode.OK)
            Assert.AreEqual(18.5, (await Json(ok)).GetProperty("price").GetDouble(), 0.001);
        else
            Assert.AreEqual(HttpStatusCode.BadRequest, ok.StatusCode, await ok.Content.ReadAsStringAsync());
    }
}
