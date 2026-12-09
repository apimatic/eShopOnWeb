using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests against the Maxio sandbox (Maxio:* settings come from user-secrets; nothing is stubbed).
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

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task AnonymousCallsAreRejected()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRequireTheAdministratorRole()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanWithAnUnknownBrandIsRefusedWithAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Whatever", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Unknown brand");
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..6];

        // staff add two plans
        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = await Json(created);
        var createdB = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 20, brand = "Azure" });
        var planB = await Json(createdB);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(1250, planA.GetProperty("priceInCents").GetInt64());

        // shopper sees them in the plan list
        var plans = await shopper.GetStringAsync("/api/plans");
        StringAssert.Contains(plans, handleA);

        // subscribe without card details; a second subscription to the same plan is a conflict
        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("subscriptionId").GetInt32();
        var again = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        // several plans at once
        var second = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());

        // page: they owe the first invoice, so paid is false
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // not someone else's: the administrator is a different customer
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsync($"/api/subscriptions/{id}/cancel", null)).StatusCode);

        // pause / resume
        var paused = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/resume", null)).StatusCode);

        // cancel, switch while cancelled, restart
        var canceled = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switched)).GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        // usage: a valid day answers, a malformed one is a 400
        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date
        var target = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var next = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = target });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(next)).GetProperty("nextBillingAt").GetString(), target);
        var past = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, past.StatusCode);
    }
}
