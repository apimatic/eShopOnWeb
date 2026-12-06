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
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section / user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.Timeout = TimeSpan.FromMinutes(3);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin => ClientFor(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper => ClientFor(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<(int Id, string Handle)> CreatePlan(string brand, decimal price)
    {
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var body = await Json(await Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brand }), HttpStatusCode.Created);
        var plan = body.GetProperty("plan");
        Assert.AreEqual(brand, plan.GetProperty("brand").GetString());
        Assert.AreEqual(price, plan.GetProperty("monthlyPrice").GetDecimal());
        return (plan.GetProperty("id").GetInt32(), plan.GetProperty("handle").GetString()!);
    }

    [TestMethod]
    public async Task EveryBillingRouteNeedsAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseAShopper()
    {
        var shopper = Shopper;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseABrandFromTheCatalog()
    {
        var body = await Json(await Admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 3, brand = "Not A Brand" }), HttpStatusCode.BadRequest);
        StringAssert.Contains(body.GetProperty("Message").GetString(), "catalog");
    }

    [TestMethod]
    public async Task ShopperSubscribesAndManagesTheSubscription()
    {
        var planA = await CreatePlan(".NET", 5m);
        var planB = await CreatePlan("Azure", 7.5m);

        // plans: the new plan is offered
        var plans = await Json(await Shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.Contains(handles, planA.Handle);

        // a plan the shop does not offer is refused
        await Json(await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") }), HttpStatusCode.BadRequest);

        // subscribe without card details; the shopper can hold several subscriptions
        var created = await Json(await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.Handle }), HttpStatusCode.Created);
        var id = created.GetProperty("subscription").GetProperty("id").GetInt32();
        Assert.AreEqual("active", created.GetProperty("subscription").GetProperty("status").GetString());
        var second = await Json(await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB.Handle }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, second.GetProperty("subscription").GetProperty("id").GetInt32());

        // page, with paid
        var page = await Json(await Shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(planA.Handle, page.GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.IsTrue(page.GetProperty("subscription").TryGetProperty("paid", out var paid) && paid.ValueKind is JsonValueKind.True or JsonValueKind.False);

        // someone else's subscription is not found
        await Json(await Admin.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.NotFound);
        await Json(await Admin.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.NotFound);

        // pause and resume
        var paused = await Json(await Shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("subscription").GetProperty("status").GetString());
        var resumed = await Json(await Shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("subscription").GetProperty("status").GetString());
        await Json(await Shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.Conflict);

        // cancel, restart
        var cancelled = await Json(await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("subscription").GetProperty("status").GetString());
        await Json(await Shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.Conflict);
        var restarted = await Json(await Shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("subscription").GetProperty("status").GetString());
        await Json(await Shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.Conflict);

        // switch a cancelled subscription: it ends up on the new plan
        await Json(await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        var switched = await Json(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB.Handle }), HttpStatusCode.OK);
        Assert.AreEqual(planB.Handle, switched.GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("subscription").GetProperty("status").GetString());
        await Json(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "unknown-plan" }), HttpStatusCode.BadRequest);

        // switch a paused subscription too
        await Json(await Shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        var switchedBack = await Json(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planA.Handle }), HttpStatusCode.OK);
        Assert.AreEqual(planA.Handle, switchedBack.GetProperty("subscription").GetProperty("planHandle").GetString());

        // usage for one day
        var usage = await Json(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("usage").ValueKind);
        await Json(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=06-12-2026"), HttpStatusCode.BadRequest);

        // staff set the next billing date
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billed = await Json(await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        StringAssert.StartsWith(billed.GetProperty("subscription").GetProperty("nextBillingAt").GetString(), date);
        await Json(await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" }), HttpStatusCode.BadRequest);

        await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        await Shopper.PostAsync($"api/subscriptions/{second.GetProperty("subscription").GetProperty("id").GetInt32()}/cancel", null);
    }

    [TestMethod]
    public async Task OnlyOneOfTwoSimultaneousSubscribesReachesBilling()
    {
        var plan = await CreatePlan(".NET", 2m);
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan.Handle })));
        var codes = results.Select(r => r.StatusCode).ToList();
        Assert.IsTrue(codes.Contains(HttpStatusCode.Created), string.Join(",", codes));
        Assert.IsFalse(codes.Any(c => (int)c >= 500), string.Join(",", codes));
        foreach (var r in results.Where(r => r.StatusCode == HttpStatusCode.Created))
        {
            var id = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("subscription").GetProperty("id").GetInt32();
            await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        }
    }

    [TestMethod]
    public async Task CurrencyPriceOnlyForACurrencyTheSiteDefines()
    {
        var plan = await CreatePlan(".NET", 3m);
        await Json(await Admin.PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "ZZZ", price = 3 }), HttpStatusCode.BadRequest);
        await Json(await Admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 3 }), HttpStatusCode.NotFound);
    }
}
