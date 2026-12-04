using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the Maxio sandbox (credentials come from the Maxio: configuration section,
/// i.e. user-secrets / environment). Nothing here stubs Maxio.
/// </summary>
[TestClass]
public class SubscriptionBillingTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string> NewPlanHandle(string name, string brand = "Azure")
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var plan = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name, price = 4.5m, brand }), HttpStatusCode.Created);
        return plan.GetProperty("handle").GetString()!;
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
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanMustBelongToACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope " + Guid.NewGuid().ToString("N"), price = 1, brand = "No such brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscribesManagesAndSwitchesAPlan()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var first = await NewPlanHandle("Test A " + suffix);
        var second = await NewPlanHandle("Test B " + suffix, ".NET");

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        Assert.IsTrue(plans.GetProperty("plans").GetArrayLength() > 0);

        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = first }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(first, sub.GetProperty("planHandle").GetString());

        // a second subscription to another plan is allowed
        var other = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = second }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, other.GetProperty("id").GetInt32());

        // `paid` is false while money is owed
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

        // someone else's subscription looks like a missing one
        var stranger = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        var canceled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());

        // switching works on a canceled subscription, and puts the subscription on the new plan
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = second }), HttpStatusCode.OK);
        Assert.AreEqual(second, switched.GetProperty("planHandle").GetString());

        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.AreEqual(second, restarted.GetProperty("planHandle").GetString());

        // usage: a valid empty day, and a bad date is refused
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2020-01-01"), HttpStatusCode.OK);
        Assert.AreEqual(0, usage.GetProperty("components").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);
    }

    [TestMethod]
    public async Task StaffSetTheNextBillingDateInTheAccountsCalendar()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var handle = await NewPlanHandle("Test C " + suffix);
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();

        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var result = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        Assert.IsTrue(result.GetProperty("nextBillingAt").GetString()!.StartsWith(date), result.ToString());

        var past = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, past.StatusCode);
    }
}
