using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.Extensions.DependencyInjection;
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
/// These tests talk to the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// loaded from user-secrets); nothing about Maxio is stubbed.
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

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<JsonElement>());

    private static async Task<string> CreatePlanAsync(string brand = "Azure")
    {
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name, price = 7.5m, brand });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var r = await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await Shopper().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustBelongToACatalogBrand()
    {
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "Nope " + Guid.NewGuid().ToString("N")[..6], price = 1, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "brand");
    }

    [TestMethod]
    public async Task PlanIsListedAndDuplicateNameIsRefused()
    {
        var name = "Dup " + Guid.NewGuid().ToString("N")[..8];
        var first = await Admin().PostAsJsonAsync("api/admin/plans", new { name, price = 3m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var handle = (await Json(first)).GetProperty("handle").GetString();

        var second = await Admin().PostAsJsonAsync("api/admin/plans", new { name, price = 3m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);

        var plans = await Json(await Shopper().GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));
    }

    [TestMethod]
    public async Task SubscribeLifecycleAgainstSandbox()
    {
        var shopper = Shopper();
        var planA = await CreatePlanAsync("Azure");
        var planB = await CreatePlanAsync(".NET");

        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Json(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a priced plan with no card leaves the shopper owing money");

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA })).StatusCode);

        // The shopper can hold several plans at once.
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());

        // Somebody else's subscription is not found.
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().GetAsync($"api/subscriptions/{id}")).StatusCode);

        var paused = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual("on_hold", (await Json(paused)).GetProperty("state").GetString());
        // Pausing twice converges instead of failing.
        paused = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, paused.StatusCode);
        var resumed = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await Json(resumed)).GetProperty("state").GetString());

        var canceled = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await Json(canceled)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        // Switching a canceled subscription puts it on the new plan.
        var planC = await CreatePlanAsync("Azure");
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planC });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(planC, (await Json(switched)).GetProperty("planHandle").GetString());

        var restarted = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual("active", (await Json(restarted)).GetProperty("state").GetString());
        Assert.AreEqual(planC, (await Json(await shopper.GetAsync($"api/subscriptions/{id}"))).GetProperty("planHandle").GetString());

        // Staff set the next billing date.
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var nbd = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());
        Assert.IsTrue((await Json(nbd)).GetProperty("nextAssessmentAt").GetString()!.StartsWith(date));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2000-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task UsageForASingleDayComesFromMaxio()
    {
        var shopper = Shopper();
        var plan = await CreatePlanAsync("Azure");
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("id").GetInt32();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var before = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}"));
        var components = before.GetProperty("components").EnumerateArray().ToList();
        if (components.Count == 0)
            Assert.Inconclusive("The sandbox subscription carries no metered component to record usage on.");

        // Another system records usage in Maxio; this test plays that system.
        var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var componentId = components[0].GetProperty("componentId").GetInt32();
        var recorded = await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
            ComponentId = ComponentIdModel.Int(componentId),
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 3, Memo = "billing test" } }
        });
        var day = recorded.Usage.CreatedAt!.Value.ToString("yyyy-MM-dd");

        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={day}"));
        var comp = usage.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.IsTrue(comp.GetProperty("total").GetDecimal() >= 3m);
        Assert.IsTrue(comp.GetProperty("entries").EnumerateArray().Any(e => e.GetProperty("memo").GetString() == "billing test"));

        var other = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2001-01-01"));
        Assert.AreEqual(0m, other.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("total").GetDecimal()));
    }

    [TestMethod]
    public async Task CurrencyPriceRefusalsAreAnswered()
    {
        var plans = await Json(await Shopper().GetAsync("api/plans"));
        var planId = plans.GetProperty("plans")[0].GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1m })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin().PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "??", price = 1m })).StatusCode);
        var r = await Admin().PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 1.5m });
        // Either the site defines EUR (success) or Maxio refuses with a reason; never an empty answer.
        Assert.IsTrue(r.StatusCode == HttpStatusCode.OK || (int)r.StatusCode is >= 400 and < 500, r.StatusCode.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(await r.Content.ReadAsStringAsync()));
    }
}
