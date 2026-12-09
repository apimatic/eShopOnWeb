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
/// i.e. user-secrets); Maxio is never stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanForUnknownBrandIsRefused()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffPlanShopperSubscribeSwitchPauseCancelFlow()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var a = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Flow A " + suffix, monthlyPrice = 5.5m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var b = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Flow B " + suffix, monthlyPrice = 8, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode, await b.Content.ReadAsStringAsync());
        var handleA = (await a.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        var handleB = (await b.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var plans = await (await shopper.GetAsync("/api/plans")).Content.ReadAsStringAsync();
        StringAssert.Contains(plans, handleA);

        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        // another signed-in user does not see it
        var other = await admin.GetAsync($"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var paused = await shopper.PostAsync($"/api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, paused.StatusCode, await paused.Content.ReadAsStringAsync());
        var resumed = await shopper.PostAsync($"/api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resumed.StatusCode, await resumed.Content.ReadAsStringAsync());

        var canceled = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, canceled.StatusCode);
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var body = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("active", body.GetProperty("state").GetString());
        Assert.AreEqual(handleB, body.GetProperty("planHandle").GetString());

        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        var badDate = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=nope");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);

        var next = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());

        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }
}
