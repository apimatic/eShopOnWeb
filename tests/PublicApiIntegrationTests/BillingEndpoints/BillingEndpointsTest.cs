using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the Maxio sandbox configured under the "Maxio:" settings (user-secrets); nothing is stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRejectShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRefusesUnknownBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRefusesPlanThatIsNotOffered()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "IT A " + suffix, monthlyPrice = 3.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var planA = (await Json(created)).GetProperty("handle").GetString()!;
        var planB = (await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "IT B " + suffix, monthlyPrice = 4, brand = "Azure" }))).GetProperty("handle").GetString()!;

        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetRawText(), planA);

        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode);
        var sub = await Json(subscribed);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a fresh invoice-based subscription owes money");

        // a repeat of the same request is the same subscription
        var again = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }));
        Assert.AreEqual(id, again.GetProperty("id").GetInt32());

        // another user cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);

        // switching a cancelled subscription puts the shopper on the new plan
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);

        var next = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // cleanup
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
