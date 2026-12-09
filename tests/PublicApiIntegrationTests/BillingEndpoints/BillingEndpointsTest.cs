using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Models = MaxioAdvancedBilling.Models;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end against the real Maxio sandbox site (settings come from the Maxio: configuration section /
/// user-secrets). Nothing is stubbed.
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

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<(string Handle, int Id)> NewPlan(string label)
    {
        var name = $"{label} {Guid.NewGuid():N}".Substring(0, 24);
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name, price = 12.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var plan = await Body(response);
        Assert.AreEqual(12.5m, plan.GetProperty("price").GetDecimal());
        Assert.AreEqual("Azure", plan.GetProperty("brand").GetString());
        return (plan.GetProperty("handle").GetString()!, plan.GetProperty("id").GetInt32());
    }

    private static async Task<int> Subscribe(string handle)
    {
        var response = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Body(response)).GetProperty("id").GetInt32();
    }

    private static string StateOf(JsonElement e) => e.GetProperty("state").GetString()!;

    [TestMethod]
    public async Task EndpointsRequireTheRightIdentity()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task AdminCreatesPlanThatShoppersCanList()
    {
        var (handle, _) = await NewPlan("Listed");
        var response = await Shopper.GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        var plans = (await Body(response)).GetProperty("plans").EnumerateArray().ToList();
        Assert.IsTrue(plans.Any(p => p.GetProperty("handle").GetString() == handle));
    }

    [TestMethod]
    public async Task NewPlanNeedsAnExistingBrandAndAPrice()
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "No Brand " + Guid.NewGuid().ToString("N").Substring(0, 6), price = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "No Price", brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanIsRefused()
    {
        var response = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceForACurrencyTheSiteLacksIsRefusedWithAReason()
    {
        var (_, id) = await NewPlan("Cur");
        var response = await Admin.PostAsJsonAsync($"api/admin/plans/{id}/currency-prices", new { currency = "ZZZ", price = 10 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "ZZZ");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "ZZZ", price = 10 })).StatusCode);
    }

    [TestMethod]
    public async Task ShopperRunsASubscriptionThroughItsLifecycle()
    {
        var (planA, _) = await NewPlan("LifeA");
        var (planB, _) = await NewPlan("LifeB");
        var id = await Subscribe(planA);

        // Subscription page: money is owed until it is paid
        var page = await Body(await Shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", StateOf(page));
        Assert.AreEqual(planA, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean(), "a priced plan with an open first invoice is not paid");

        // Only the owner sees it or changes it
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // Pause and resume
        Assert.AreEqual("on_hold", StateOf(await Body(await Shopper.PostAsync($"api/subscriptions/{id}/pause", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", StateOf(await Body(await Shopper.PostAsync($"api/subscriptions/{id}/resume", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        // Cancel, then switch the cancelled subscription: it ends up active on the new plan
        Assert.AreEqual("canceled", StateOf(await Body(await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null))));
        var switched = await Body(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual("active", StateOf(switched));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());

        // Cancel and restart
        await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("active", StateOf(await Body(await Shopper.PostAsync($"api/subscriptions/{id}/restart", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        // Switch an active one, and to a plan that is not offered
        var back = await Body(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planA }));
        Assert.AreEqual(planA, back.GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "nope-" + Guid.NewGuid().ToString("N") })).StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanHoldSeveralSubscriptionsAtOnce()
    {
        var (planA, _) = await NewPlan("MultiA");
        var (planB, _) = await NewPlan("MultiB");
        var first = await Subscribe(planA);
        var second = await Subscribe(planB);
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(HttpStatusCode.OK, (await Shopper.GetAsync($"api/subscriptions/{first}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Shopper.GetAsync($"api/subscriptions/{second}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminSetsNextBillingDate()
    {
        var (plan, _) = await NewPlan("Bill");
        var id = await Subscribe(plan);
        var date = DateTime.UtcNow.Date.AddDays(60);
        var text = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var response = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = text });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var next = DateTimeOffset.Parse((await Body(response)).GetProperty("nextBillingAt").GetString()!, CultureInfo.InvariantCulture);
        Assert.AreEqual(date.Date, next.DateTime.Date);

        var read = await Body(await Shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(date.Date, DateTimeOffset.Parse(read.GetProperty("nextBillingAt").GetString()!, CultureInfo.InvariantCulture).DateTime.Date);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "soon" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = text })).StatusCode);
    }

    [TestMethod]
    public async Task UsageForADayComesFromMaxio()
    {
        var (plan, _) = await NewPlan("Use");
        var id = await Subscribe(plan);
        var sub = await Body(await Shopper.GetAsync($"api/subscriptions/{id}"));
        var offset = DateTimeOffset.Parse(sub.GetProperty("nextBillingAt").GetString()!, CultureInfo.InvariantCulture).Offset;
        string Day(int addDays) => DateTimeOffset.UtcNow.ToOffset(offset).AddDays(addDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}/usage?date={Day(0)}")).StatusCode);

        var before = await Body(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={Day(0)}"));
        var components = before.GetProperty("components").EnumerateArray().ToList();
        if (components.Count == 0)
            Assert.Inconclusive("The sandbox plan has no metered component to record usage against.");
        var componentId = components[0].GetProperty("componentId").GetInt32();
        var baseline = components[0].GetProperty("totalQuantity").GetDecimal();

        // "Another system" records the usage in Maxio.
        var maxio = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = componentId,
            Body = new Models.CreateUsageRequest { Usage = new Models.CreateUsage { Quantity = 7, Memo = "integration test" } }
        });

        var after = await Body(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={Day(0)}"));
        var updated = after.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(baseline + 7, updated.GetProperty("totalQuantity").GetDecimal());

        // A different day does not include it
        var otherDay = await Body(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={Day(-10)}"));
        var other = otherDay.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(0m, other.GetProperty("totalQuantity").GetDecimal());
    }
}
