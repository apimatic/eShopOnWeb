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
/// End-to-end tests against the real Maxio sandbox (no stubbing). They need the Maxio:* settings, which come from
/// .NET user-secrets (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment), exactly as the app reads them.
/// The shopper is demouser@microsoft.com; "another shopper" is the admin account.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Staff() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<(string Handle, int Id)> NewPlan(string name, decimal price = 12.50m, string brand = "Azure")
    {
        var response = await Staff().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brand });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Body(response);
        return (body.GetProperty("handle").GetString()!, body.GetProperty("planId").GetInt32());
    }

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid():N}"[..(prefix.Length + 9)];

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var response = await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);

        response = await Shopper().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);

        response = await Shopper().PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 10 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseABrandFromTheCatalog()
    {
        var response = await Staff().PostAsJsonAsync("api/admin/plans", new { name = Unique("NoBrand"), monthlyPrice = 5m, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "catalog");
    }

    [TestMethod]
    public async Task NewPlanAppearsInThePlanList()
    {
        var name = Unique("Listed");
        var (handle, id) = await NewPlan(name, 7.25m);

        var response = await Shopper().GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        var plans = (await Body(response)).GetProperty("plans").EnumerateArray().ToList();
        var mine = plans.Single(p => p.GetProperty("handle").GetString() == handle);
        Assert.AreEqual(id, mine.GetProperty("planId").GetInt32());
        Assert.AreEqual(7.25m, mine.GetProperty("monthlyPrice").GetDecimal());
        Assert.AreEqual("Azure", mine.GetProperty("brand").GetString());

        // Same brand + name again is refused.
        var again = await Staff().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.25m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRejectsAnUnknownPlan()
    {
        var response = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var planA = await NewPlan(Unique("LifeA"), 10m);
        var planB = await NewPlan(Unique("LifeB"), 20m);
        var planC = await NewPlan(Unique("LifeC"), 30m);
        var shopper = Shopper();

        // Subscribe without card details; the shopper owes the plan price, so paid is false.
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.Handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var subA = await Body(created);
        var idA = subA.GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(planA.Handle, subA.GetProperty("planHandle").GetString());
        Assert.IsFalse(subA.GetProperty("paid").GetBoolean());

        // Same plan twice is refused, a second, different plan is fine (several subscriptions at once).
        var dup = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.Handle });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);
        var createdB = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB.Handle });
        Assert.AreEqual(HttpStatusCode.Created, createdB.StatusCode, await createdB.Content.ReadAsStringAsync());
        var idB = (await Body(createdB)).GetProperty("subscriptionId").GetInt32();
        Assert.AreNotEqual(idA, idB);

        // The subscription page.
        var page = await shopper.GetAsync($"api/subscriptions/{idA}");
        page.EnsureSuccessStatusCode();
        Assert.IsFalse((await Body(page)).GetProperty("paid").GetBoolean());

        // Someone else's subscription is indistinguishable from a missing one.
        var other = await Staff().GetAsync($"api/subscriptions/{idA}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
        var otherPause = await Staff().PostAsync($"api/subscriptions/{idA}/pause", null);
        Assert.AreEqual(HttpStatusCode.NotFound, otherPause.StatusCode);
        var missing = await shopper.GetAsync("api/subscriptions/999999999");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);

        // Resume needs a paused subscription.
        var badResume = await shopper.PostAsync($"api/subscriptions/{idA}/resume", null);
        Assert.AreEqual(HttpStatusCode.Conflict, badResume.StatusCode);

        // Pause and resume.
        var pause = await shopper.PostAsync($"api/subscriptions/{idA}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        Assert.AreEqual("on_hold", (await Body(pause)).GetProperty("state").GetString());
        var resume = await shopper.PostAsync($"api/subscriptions/{idA}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        Assert.AreEqual("active", (await Body(resume)).GetProperty("state").GetString());

        // Cancel, and cancelling twice is refused.
        var cancel = await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Body(cancel)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);

        // Switch plan on a cancelled subscription: it ends up on the new plan.
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = planC.Handle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(planC.Handle, (await Body(switched)).GetProperty("planHandle").GetString());
        var afterSwitch = await Body(await shopper.GetAsync($"api/subscriptions/{idA}"));
        Assert.AreEqual(planC.Handle, afterSwitch.GetProperty("planHandle").GetString());

        // An unknown plan cannot be switched to.
        var badSwitch = await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = "nope-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, badSwitch.StatusCode);

        // Restart the cancelled subscription.
        var restart = await shopper.PostAsync($"api/subscriptions/{idA}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        Assert.AreEqual("active", (await Body(restart)).GetProperty("state").GetString());

        // Switch an active subscription (migration path).
        var migrate = await shopper.PostAsJsonAsync($"api/subscriptions/{idB}/switch", new { planHandle = planA.Handle });
        Assert.AreEqual(HttpStatusCode.OK, migrate.StatusCode, await migrate.Content.ReadAsStringAsync());
        Assert.AreEqual(planA.Handle, (await Body(migrate)).GetProperty("planHandle").GetString());

        // Usage for a day: validated date, ownership, and a well-formed answer.
        var usage = await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Array, (await Body(usage)).GetProperty("components").ValueKind);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=yesterday")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{idA}/usage")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Staff().GetAsync($"api/subscriptions/{idA}/usage?date=2026-01-01")).StatusCode);

        // Staff set the next billing date; Maxio then bills on it.
        var target = DateTime.UtcNow.Date.AddDays(45);
        var set = await Staff().PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        var nextBilling = (await Body(set)).GetProperty("nextBillingAt").GetDateTimeOffset();
        Assert.AreEqual(target.Date, nextBilling.Date);
        var past = await Staff().PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, past.StatusCode);
        var unknown = await Staff().PutAsJsonAsync("api/admin/subscriptions/999999999/next-billing-date", new { date = target.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceIsValidatedAndOnlyAcceptedForCurrenciesTheSiteDefines()
    {
        var plan = await NewPlan(Unique("Money"), 9m);

        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Staff().PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "EURO", price = 10 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Staff().PostAsJsonAsync("api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 10 })).StatusCode);

        // Maxio decides whether the site has the currency enabled: either it is stored and read back, or refused with a reason.
        var response = await Staff().PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "EUR", price = 10 });
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.Created)
        {
            Assert.AreEqual(10m, (await Body(response)).GetProperty("price").GetDecimal());
        }
        else
        {
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode, text);
            StringAssert.Contains(text, "EUR");
        }
    }
}
