using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the Maxio sandbox (credentials come from the Maxio: configuration section, i.e. user-secrets).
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

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = "Other" }));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWith400()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = "No such brand" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans
        var planA = await CreatePlan(admin, $"Test A {suffix}", 5.25m);
        var planB = await CreatePlan(admin, $"Test B {suffix}", 7m);

        // the shopper sees them
        var plans = await shopper.GetAsync("api/plans");
        plans.EnsureSuccessStatusCode();
        StringAssert.Contains(await plans.Content.ReadAsStringAsync(), planA);

        // unknown plan -> 404 with a reason
        var unknown = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan-" + suffix }));
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // subscribe, and the subscription page says money is owed
        var created = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = Parse(await created.Content.ReadAsStringAsync()).GetProperty("subscription");
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean());

        // the same plan again is a second subscription (several at once)
        var again = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);

        // not somebody else's
        var stranger = await admin.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        // pause, resume, switch, cancel, switch while canceled, restart
        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = planB }))));
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));
        var switched = await shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        StringAssert.Contains(await switched.Content.ReadAsStringAsync(), planA);
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/restart", null)));

        // usage: bad date is a 400, a good one is answered
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // staff set the next billing date
        var next = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date = "2037-03-10" }));
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        StringAssert.Contains(await next.Content.ReadAsStringAsync(), "2037-03-10");

        // clean up
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    private static async Task<string> CreatePlan(HttpClient admin, string name, decimal price)
    {
        var response = await admin.PostAsync("api/admin/plans", Json(new { name, monthlyPrice = price, brand = "Other" }));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return Parse(await response.Content.ReadAsStringAsync()).GetProperty("plan").GetProperty("handle").GetString()!;
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        return Parse(body).GetProperty("subscription").GetProperty("state").GetString();
    }
}
