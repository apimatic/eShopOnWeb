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
/// These tests call the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// loaded from user-secrets). Nothing about Maxio is stubbed.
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

    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Shopper(string name) => ClientFor(ApiTokenHelper.CreateToken(name, new string[] { }));

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Shopper("lister@example.com").GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.AreEqual(JsonValueKind.Array, body.GetProperty("plans").ValueKind);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        var shopper = Shopper("shopper@example.com");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseABrandOfTheCatalog()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 3, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = Admin();

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 4.5m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = await Json(created);
        Assert.AreEqual(450, planA.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual("Azure", planA.GetProperty("brand").GetString());
        var handleA = planA.GetProperty("handle").GetString();

        var createdB = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 6, brand = ".NET" });
        var handleB = (await Json(createdB)).GetProperty("handle").GetString();

        var shopper = Shopper($"shopper-{suffix}@example.com");
        var stranger = Shopper($"stranger-{suffix}@example.com");

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var subscription = await Json(sub);
        var id = subscription.GetProperty("id").GetInt32();
        Assert.IsFalse(subscription.GetProperty("paid").GetBoolean(), "an unpaid invoice is owed");

        // a second plan at the same time
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);

        // someone else's subscription looks like it does not exist
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var read = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(handleA, read.GetProperty("planHandle").GetString());

        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // switch a cancelled subscription: it ends up on the new plan
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        // restart works on a cancelled subscription
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // usage for a day with nothing recorded is an empty list
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2020-01-01"));
        Assert.AreEqual(0, usage.GetProperty("usages").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date
        var date = DateTime.UtcNow.AddMonths(2).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(moved)).GetProperty("nextAssessmentAt").GetString(), date);
    }
}
