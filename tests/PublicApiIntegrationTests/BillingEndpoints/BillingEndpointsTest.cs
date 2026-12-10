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
/// These tests talk to the real Maxio sandbox configured through the Maxio: settings (user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static string NewShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static async Task<string> FirstPlanHandle(HttpClient client)
    {
        var response = await client.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await JsonOf(response)).GetProperty("plans");
        Assert.IsTrue(plans.GetArrayLength() > 0, "the sandbox has no plan in a catalog brand");
        return plans[0].GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, catalogBrandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRejectsAnUnknownPlan()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var shopper = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var handle = await FirstPlanHandle(shopper);

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt32();

        // the same plan twice is refused
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle })).StatusCode);

        var page = await JsonOf(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

        // somebody else's subscription looks like a missing one
        var other = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual("on_hold", (await JsonOf(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await JsonOf(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await JsonOf(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual("active", (await JsonOf(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=10-12-2026")).StatusCode);

        // switch to another plan, then cancel and switch the cancelled one
        var plans = (await JsonOf(await shopper.GetAsync("api/plans"))).GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()!).ToList();
        var next = plans.First(h => h != handle);
        var switched = await JsonOf(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = next }));
        Assert.AreEqual(next, switched.GetProperty("planHandle").GetString());
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        var again = plans.First(h => h != next);
        var switchedCancelled = await JsonOf(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = again }));
        Assert.AreEqual(again, switchedCancelled.GetProperty("planHandle").GetString());

        // staff: next billing date
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var set = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        Assert.IsTrue((await JsonOf(set)).GetProperty("nextBillingAt").GetString()!.StartsWith(date));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task StaffAddAPlanForACatalogBrand()
    {
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var name = "Test plan " + Guid.NewGuid().ToString("N")[..8];

        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 5, catalogBrandId = 9999 })).StatusCode);

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 5.5, catalogBrandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 5.5, catalogBrandId = 1 })).StatusCode);

        var shopper = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var plans = (await JsonOf(await shopper.GetAsync("api/plans"))).GetProperty("plans").EnumerateArray();
        Assert.IsTrue(plans.Any(p => p.GetProperty("name").GetString() == name && p.GetProperty("monthlyPrice").GetDecimal() == 5.5m));

        var planId = (await JsonOf(created)).GetProperty("id").GetInt32();
        // a currency the site does not define is refused by Maxio with its reason, as a 4xx
        var price = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 4 });
        Assert.IsTrue((int)price.StatusCode is >= 400 and < 500, await price.Content.ReadAsStringAsync());
    }
}
