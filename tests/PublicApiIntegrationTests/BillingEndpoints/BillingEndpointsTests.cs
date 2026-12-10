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
/// Runs against the Maxio sandbox named by the Maxio:* settings (user-secrets in Development). No Maxio answer is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseAShopper()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task RefusalsCarryAReason()
    {
        var shopper = Shopper();
        var bad = await shopper.GetAsync("api/subscriptions/abc");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        StringAssert.Contains(await bad.Content.ReadAsStringAsync(), "subscriptionId");

        var noPlan = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.NotFound, noPlan.StatusCode);

        var badBrand = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, badBrand.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var admin = Admin();
        var shopper = Shopper();

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 4.5m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;
        var createdB = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 6m, brand = "Azure" });
        var planB = (await createdB.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;

        var plans = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        StringAssert.Contains(plans.GetRawText(), planA);

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscriptionId").GetInt32();

        // the same plan twice is refused; a different plan is allowed
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB })).StatusCode);

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind); // the first invoice is still owed

        // somebody else's subscription is not found
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.Conflict, switched.StatusCode); // already holds planB from above
        var planC = (await (await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test C {suffix}", monthlyPrice = 8m, brand = "Azure" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;
        var switchedC = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planC });
        Assert.AreEqual(HttpStatusCode.OK, switchedC.StatusCode, await switchedC.Content.ReadAsStringAsync());
        Assert.AreEqual(planC, (await switchedC.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());

        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/restart", null)));

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);

        var when = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = when });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.Contains((await moved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nextBillingAt").GetString(), when);
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString();
    }
}
