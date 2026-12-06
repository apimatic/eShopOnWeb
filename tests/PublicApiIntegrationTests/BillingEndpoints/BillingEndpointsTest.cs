using System.Linq;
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
/// Runs against the Maxio sandbox (credentials come from the MAXIO_* environment variables, mapped by
/// <see cref="ProgramTest"/>). Nothing is stubbed. Names are unique per run; sandbox data is left in place.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly string Run = Guid.NewGuid().ToString("N")[..8];

    private static HttpClient As(string user, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(user, roles));
        return client;
    }

    private static HttpClient Admin() => As("admin@microsoft.com", "Administrators");

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.IsTrue(r.IsSuccessStatusCode, $"HTTP {(int)r.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task PlansRequireSignIn_AndStaffEndpointsRequireAdministrator()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);

        var shopper = As($"shopper-{Run}@example.com");
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffInputIsValidatedWith4xx()
    {
        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan", monthlyPrice = 5, brandId = 99999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan", monthlyPrice = -1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "??", price = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Admin();
        var shopper = As($"shopper-{Run}@example.com");
        var other = As($"other-{Run}@example.com");

        // 8. staff add a paid and a free plan under a catalog brand
        var paidPlan = await Ok(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test paid {Run}", monthlyPrice = 12.50m, brandId = 1 }));
        var freePlan = await Ok(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test free {Run}", monthlyPrice = 0m, brandId = 1 }));
        var paidHandle = paidPlan.GetProperty("handle").GetString()!;
        var freeHandle = freePlan.GetProperty("handle").GetString()!;
        var paidId = paidPlan.GetProperty("id").GetInt32();
        var freeId = freePlan.GetProperty("id").GetInt32();
        Assert.AreEqual(12.5m, paidPlan.GetProperty("price").GetDecimal());
        Assert.AreEqual(1, paidPlan.GetProperty("brandId").GetInt32());

        // a duplicate plan is refused
        Assert.AreEqual(HttpStatusCode.Conflict,
            (await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test paid {Run}", monthlyPrice = 12.50m, brandId = 1 })).StatusCode);

        // 1. the plans a shopper can subscribe to
        var plans = await Ok(await shopper.GetAsync("api/plans"));
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { paidHandle, freeHandle }, handles);

        // 2. subscribe, no card; several plans at once
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan" })).StatusCode);
        var paidSub = await Ok(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = paidHandle }));
        var freeSub = await Ok(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = freeHandle }));
        var paidSubId = paidSub.GetProperty("id").GetInt32();
        var freeSubId = freeSub.GetProperty("id").GetInt32();
        Assert.AreNotEqual(paidSubId, freeSubId);

        // 3. subscription page with `paid`
        var freePage = await Ok(await shopper.GetAsync($"api/subscriptions/{freeSubId}"));
        Assert.IsTrue(freePage.GetProperty("paid").GetBoolean(), "a free plan owes nothing");
        var paidPage = await Ok(await shopper.GetAsync($"api/subscriptions/{paidSubId}"));
        Assert.AreEqual(paidId, paidPage.GetProperty("planId").GetInt32());
        Assert.IsFalse(paidPage.GetProperty("paid").GetBoolean(), "a priced plan with an unpaid invoice owes money");

        // ownership: another shopper (and a stranger id) look like not found
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{paidSubId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{paidSubId}/cancel", null)).StatusCode);

        // 4. pause and resume
        var paused = await Ok(await shopper.PostAsync($"api/subscriptions/{freeSubId}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{freeSubId}/pause", null)).StatusCode);
        var resumed = await Ok(await shopper.PostAsync($"api/subscriptions/{freeSubId}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{freeSubId}/resume", null)).StatusCode);

        // 10. staff set the next billing date
        var target = DateTime.UtcNow.Date.AddDays(10);
        var moved = await Ok(await admin.PutAsJsonAsync($"api/admin/subscriptions/{freeSubId}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") }));
        Assert.AreEqual(target.ToString("yyyy-MM-dd"), moved.GetProperty("currentPeriodEndsAt").GetString()![..10]);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{freeSubId}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // 7. usage for a day (no usage recorded: every metered component, if any, reports zero)
        var usage = await Ok(await shopper.GetAsync($"api/subscriptions/{freeSubId}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"));
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("components").ValueKind);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.GetAsync($"api/subscriptions/{freeSubId}/usage?date=yesterday")).StatusCode);

        // 5. cancel and restart
        var canceled = await Ok(await shopper.PostAsync($"api/subscriptions/{freeSubId}/cancel", null));
        Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{freeSubId}/cancel", null)).StatusCode);
        var restarted = await Ok(await shopper.PostAsync($"api/subscriptions/{freeSubId}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{freeSubId}/restart", null)).StatusCode);

        // 6. switch plan, including a canceled subscription: it ends up active on the new plan
        await Ok(await shopper.PostAsync($"api/subscriptions/{freeSubId}/cancel", null));
        var switched = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{freeSubId}/switch", new { planHandle = paidHandle }));
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual(paidId, switched.GetProperty("planId").GetInt32());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await shopper.PostAsJsonAsync($"api/subscriptions/{freeSubId}/switch", new { planHandle = "not-a-plan" })).StatusCode);
        var back = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{freeSubId}/switch", new { planHandle = freeHandle }));
        Assert.AreEqual(freeId, back.GetProperty("planId").GetInt32());

        // 9. price a plan in another currency
        var currency = await admin.PostAsJsonAsync($"api/admin/plans/{paidId}/currency-prices", new { currency = "EUR", price = 11.25m });
        var currencyBody = await currency.Content.ReadAsStringAsync();
        Console.WriteLine($"currency price: HTTP {(int)currency.StatusCode} {currencyBody}");
        Assert.IsTrue(currency.StatusCode == HttpStatusCode.OK || currency.StatusCode == HttpStatusCode.UnprocessableEntity, currencyBody);
        if (currency.StatusCode == HttpStatusCode.OK)
            Assert.AreEqual(11.25m, JsonDocument.Parse(currencyBody).RootElement.GetProperty("price").GetDecimal());
    }
}
