using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (no stubs). Credentials come from the Maxio: configuration section
/// (user-secrets); the tests are inconclusive, not green, when they are missing.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static WebApplicationFactory<Program>? _factory;
    private static string? _skip;
    private static readonly string Run = Guid.NewGuid().ToString("N")[..8];

    [ClassInitialize]
    public static void Init(TestContext context)
    {
        try
        {
            _factory = new WebApplicationFactory<Program>();
            _ = _factory.Services;
        }
        catch (Exception ex) when (ex.ToString().Contains("Maxio:"))
        {
            _skip = "Maxio sandbox credentials are not configured (Maxio:ApiKey / Maxio:Subdomain).";
        }
    }

    private static HttpClient Client(string token)
    {
        if (_skip is not null) Assert.Inconclusive(_skip);
        var c = _factory!.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> CreatePlan(string name, decimal price, string brand = "Azure")
    {
        var r = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/admin/plans", Json(new { name = $"{name} {Run}", monthlyPrice = price, brand }));
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return await Body(r);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/admin/plans", Json(new { }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/admin/plans/1/currency-prices", Json(new { }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsync("api/admin/subscriptions/1/next-billing-date", Json(new { }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client("").GetAsync("api/plans")).StatusCode);
    }

    [TestMethod]
    public async Task PlanMustBelongToACatalogBrand()
    {
        var r = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 5, brand = "NoSuchBrand" }));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var planA = await CreatePlan("Life A", 9.5m);
        var planB = await CreatePlan("Life B", 20m);
        // repeating the create is one plan
        var again = await CreatePlan("Life A", 9.5m);
        Assert.AreEqual(planA.GetProperty("planId").GetInt32(), again.GetProperty("planId").GetInt32());
        var a = planA.GetProperty("handle").GetString()!;
        var b = planB.GetProperty("handle").GetString()!;

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var plans = await Body(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == a));

        // subscribe: double-click and parallel requests are one subscription, all successes
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsync("api/subscriptions", Json(new { planHandle = a }))));
        Assert.IsTrue(results.All(r => r.StatusCode == HttpStatusCode.Created));
        var ids = (await Task.WhenAll(results.Select(Body))).Select(x => x.GetProperty("subscriptionId").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        var id = ids[0];

        // a second plan at the same time
        var second = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = b }));
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreNotEqual(id, (await Body(second)).GetProperty("subscriptionId").GetInt32());

        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan" }))).StatusCode);

        // the page: paid is false while money is owed
        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.AreEqual(page.GetProperty("balanceDue").GetDecimal() <= 0, page.GetProperty("paid").GetBoolean());

        // someone else's subscription is not found
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        async Task<string> State(string verb)
        {
            var r = await shopper.PostAsync($"api/subscriptions/{id}/{verb}", null);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            return (await Body(r)).GetProperty("state").GetString()!;
        }

        Assert.AreEqual("on_hold", await State("pause"));
        Assert.AreEqual("on_hold", await State("pause"));     // a repeat is the same success
        Assert.AreEqual("active", await State("resume"));
        Assert.AreEqual("canceled", await State("cancel"));
        Assert.AreEqual("canceled", await State("cancel"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);

        // switching a cancelled subscription puts the shopper on the new plan
        var sw = await shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = b }));
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        var swapped = await Body(sw);
        Assert.AreEqual("active", swapped.GetProperty("state").GetString());
        Assert.AreEqual(b, swapped.GetProperty("planHandle").GetString());

        Assert.AreEqual("canceled", await State("cancel"));
        Assert.AreEqual("active", await State("restart"));

        // staff set the next billing date
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var date = DateTime.UtcNow.AddDays(45).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date }));
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(nbd)).GetProperty("nextBillingAt").GetString()!.StartsWith(date));
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date = "2001-01-01" }))).StatusCode);

        await State("cancel");
    }

    [TestMethod]
    public async Task UsageOnASingleDay()
    {
        var plan = await CreatePlan("Usage", 5m);
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var created = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = plan.GetProperty("handle").GetString() }));
        var id = (await Body(created)).GetProperty("subscriptionId").GetInt32();

        // another system records usage in Maxio: do the same through the SDK
        var maxio = _factory!.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var comps = await maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id });
        var metered = comps.Select(c => c.Component).FirstOrDefault(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null);
        if (metered is null) Assert.Inconclusive("The sandbox site attaches no metered component to a new subscription.");
        var cid = metered.ComponentId!.Value;
        await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = cid,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = $"it-{Run}" } },
        });

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var usage = await Body(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}"));
        var row = usage.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == cid);
        Assert.IsTrue(row.GetProperty("usages").EnumerateArray().Any(u => u.GetProperty("memo").GetString() == $"it-{Run}"));
        Assert.IsTrue(row.GetProperty("totalQuantity").GetDecimal() >= 7);

        var longAgo = await Body(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2020-01-01"));
        Assert.AreEqual(0, longAgo.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("usages").GetArrayLength()));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task CurrencyPriceIsRefusedWhenTheSiteLacksTheCurrency()
    {
        var plan = await CreatePlan("Cur", 12m);
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsync($"api/admin/plans/{plan.GetProperty("planId").GetInt32()}/currency-prices", Json(new { currency = "EUR", price = 10.5m }));
        // Either the site defines EUR (success) or Maxio's reason comes back as a 4xx — never a 5xx.
        Assert.IsTrue(r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.UnprocessableEntity, await r.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsync("api/admin/plans/1/currency-prices", Json(new { currency = "EUR", price = 1 }))).StatusCode);
    }
}
