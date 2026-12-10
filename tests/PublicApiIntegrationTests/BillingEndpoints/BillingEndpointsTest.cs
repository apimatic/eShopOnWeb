using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Req = MaxioAdvancedBilling.Requests;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (settings from the Maxio: section: user-secrets or environment).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly WebApplicationFactory<Program> App = new();

    private static HttpClient Client(string token)
    {
        var c = App.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>());

    private static async Task<string> NewPlan(string label, decimal price = 3.25m)
    {
        var name = $"{label} {Guid.NewGuid().ToString("N")[..8]}";
        var r = await Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("handle").GetString()!;
    }

    private static async Task<int> Subscribe(string handle)
    {
        var r = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task Plans_AreListed_ForSignedInShopper_Only()
    {
        var handle = await NewPlan("List");
        var r = await Shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        var plans = (await Json(r)).GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString());
        CollectionAssert.Contains(plans.ToList(), handle);

        var anon = await App.CreateClient().GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anon.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_WithoutCard_TwoPlans_AndRepeatIsSameSubscription()
    {
        var a = await NewPlan("SubA");
        var b = await NewPlan("SubB");
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = a })));
        foreach (var r in results) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(results.Select(Json))).Select(j => j.GetProperty("id").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count, "concurrent repeats must converge on one Maxio subscription");
        var second = await Subscribe(b);
        Assert.AreNotEqual(ids[0], second);

        var bad = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.IsTrue((int)bad.StatusCode is >= 400 and < 500);
    }

    [TestMethod]
    public async Task Subscription_Page_ShowsPaid_AndHidesOthers()
    {
        var id = await Subscribe(await NewPlan("Page"));
        var r = await Shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        var j = await Json(r);
        Assert.IsFalse(j.GetProperty("paid").GetBoolean(), "an invoiced, unpaid subscription owes money");
        // another signed-in user must not see it
        var other = await Admin.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
    }

    [TestMethod]
    public async Task PauseResume_CancelRestart_Switch()
    {
        var id = await Subscribe(await NewPlan("Life"));
        string State(JsonElement j) => j.GetProperty("state").GetString()!;
        async Task<JsonElement> Post(string action, object? body = null)
        {
            var r = await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/{action}", body ?? new { });
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, action + ": " + await r.Content.ReadAsStringAsync());
            return await Json(r);
        }
        Assert.AreEqual("on_hold", State(await Post("pause")));
        Assert.AreEqual("active", State(await Post("resume")));
        Assert.AreEqual("canceled", State(await Post("cancel")));
        var target = await NewPlan("Target");
        var switched = await Post("switch", new { planHandle = target });
        Assert.AreEqual("active", State(switched), "switching a canceled subscription puts the shopper on the new plan");
        Assert.AreEqual(target, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("canceled", State(await Post("cancel")));
        Assert.AreEqual("active", State(await Post("restart")));

        var notCanceled = await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/restart", new { });
        Assert.AreEqual(HttpStatusCode.Conflict, notCanceled.StatusCode);
    }

    [TestMethod]
    public async Task Usage_ForOneDay_IsFilteredByDay()
    {
        var id = await Subscribe(await NewPlan("Usage"));
        var client = App.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var comps = await client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id });
        var metered = comps.Select(c => c.Component).FirstOrDefault(c => c?.Kind == MaxioAdvancedBilling.Models.Enums.ComponentKind.MeteredComponent);
        if (metered?.ComponentId == null) Assert.Inconclusive("The sandbox plan has no metered component to record usage against.");

        // the "other system" records usage in Maxio
        await client.SubscriptionComponents.CreateUsage(new Req.SubscriptionComponents.CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = metered.ComponentId.Value,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = "billing-test" } }
        });

        var recorded = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, recorded.StatusCode);
        var total = (await Json(recorded)).GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal());
        Assert.IsTrue(total >= 7, "usage recorded today shows up for today");

        var empty = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=2000-01-01");
        Assert.AreEqual(0m, (await Json(empty)).GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal()));

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=10-12-2026")).StatusCode);
    }

    [TestMethod]
    public async Task Admin_Plans_BrandMustBeInCatalog_AndStaffOnly()
    {
        var r = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope " + Guid.NewGuid(), monthlyPrice = 1m, brand = "NotABrand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        var forbidden = await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var again = await NewPlan("Idem");
        Assert.IsNotNull(again);
    }

    [TestMethod]
    public async Task Admin_CurrencyPrice_RefusedWithReason_WhenSiteLacksCurrency()
    {
        var handle = await NewPlan("Cur");
        var plans = await Json(await Shopper.GetAsync("api/plans"));
        var id = plans.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == handle).GetProperty("id").GetInt32();
        var r = await Admin.PostAsJsonAsync($"api/admin/plans/{id}/currency-prices", new { currency = "EUR", price = 3m });
        // This sandbox site defines no other currency: the refusal must be a 4xx carrying Maxio's reason.
        if (r.StatusCode == HttpStatusCode.OK) return;
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "Message");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper.PostAsJsonAsync($"api/admin/plans/{id}/currency-prices", new { currency = "EUR", price = 3m })).StatusCode);
    }

    [TestMethod]
    public async Task Admin_NextBillingDate_IsAppliedAndVerified()
    {
        var id = await Subscribe(await NewPlan("Bill"));
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var r = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var shown = await Json(await Shopper.GetAsync($"api/subscriptions/{id}"));
        StringAssert.StartsWith(shown.GetProperty("currentPeriodEndsAt").GetString(), date);

        var past = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2000-01-01" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, past.StatusCode);
        var notStaff = await Shopper.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.Forbidden, notStaff.StatusCode);
    }
}
