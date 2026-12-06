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
/// End-to-end tests against the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// i.e. user-secrets or environment): nothing is stubbed.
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

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Read(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = "Azure" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/admin/plans/1/currency-prices", Json(new { currency = "EUR", price = 1 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsync("api/admin/subscriptions/1/next-billing-date", Json(new { date = "2030-01-01" }))).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsync("api/admin/plans", Json(new { name = "Brandless " + Guid.NewGuid().ToString("N")[..6], monthlyPrice = 5, brand = "No Such Brand" }));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRefusedWithAReason()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") }));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not a plan");
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/subscriptions/1/usage?date=yesterday")).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var a = await admin.PostAsync("api/admin/plans", Json(new { name = "It A " + suffix, monthlyPrice = 7.5, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var planA = (await Read(a)).GetProperty("handle").GetString()!;
        var b = await admin.PostAsync("api/admin/plans", Json(new { name = "It B " + suffix, monthlyPrice = 9, brand = "Azure" }));
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode);
        var planB = (await Read(b)).GetProperty("handle").GetString()!;

        // creating the same plan again is a conflict
        Assert.AreEqual(HttpStatusCode.Conflict,
            (await admin.PostAsync("api/admin/plans", Json(new { name = "It A " + suffix, monthlyPrice = 7.5, brand = ".NET" }))).StatusCode);

        var sub = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Read(sub)).GetProperty("subscriptionId").GetInt32();

        // the same plan twice is refused; a second plan alongside the first is fine
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planA }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planB }))).StatusCode);

        var page = await Read(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // the first invoice is still owed

        // another user's subscription is not found
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        async Task<string> State(string action)
        {
            var r = await shopper.PostAsync($"api/subscriptions/{id}/{action}", null);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, action + ": " + await r.Content.ReadAsStringAsync());
            return (await Read(r)).GetProperty("state").GetString()!;
        }

        Assert.AreEqual("on_hold", await State("pause"));
        Assert.AreEqual("active", await State("resume"));
        Assert.AreEqual("canceled", await State("cancel"));
        Assert.AreEqual("active", await State("restart"));

        var toB = await shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = planB }));
        Assert.AreEqual(HttpStatusCode.OK, toB.StatusCode, await toB.Content.ReadAsStringAsync());
        Assert.AreEqual(planB, (await Read(toB)).GetProperty("planHandle").GetString());

        Assert.AreEqual("canceled", await State("cancel"));
        // switching a cancelled subscription puts it on the new plan, active
        var switched = await shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        var s = await Read(switched);
        Assert.AreEqual("active", s.GetProperty("state").GetString());
        Assert.AreEqual(planA, s.GetProperty("planHandle").GetString());

        // usage for a day: empty for a plan without metered components
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // staff set the next billing date
        var next = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date = DateTime.UtcNow.AddMonths(2).ToString("yyyy-MM-dd") }));
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date = "2001-01-01" }))).StatusCode);
    }
}
