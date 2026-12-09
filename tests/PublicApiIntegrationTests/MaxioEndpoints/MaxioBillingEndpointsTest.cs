using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.MaxioEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (settings from the Maxio: section, loaded from user-secrets).
/// </summary>
[TestClass]
public class MaxioBillingEndpointsTest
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
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await c.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanOutsideTheCatalogBrandsIsRefused()
    {
        var c = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await c.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await c.GetAsync("api/subscriptions/1/usage?date=12-31");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        // staff add a plan under a catalog brand
        var name = "Test plan " + Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var handle = plan.GetProperty("handle").GetString()!;

        // the shopper sees it among the provider's plans
        var plans = await shopper.GetStringAsync("api/plans");
        StringAssert.Contains(plans, handle);

        // subscribe, view (money owed => paid false), pause/resume, cancel, switch while cancelled, restart
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = JsonDocument.Parse(await sub.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetInt32();

        var view = JsonDocument.Parse(await shopper.GetStringAsync($"api/subscriptions/{id}")).RootElement;
        Assert.IsFalse(view.GetProperty("paid").GetBoolean());

        // someone else's subscription is indistinguishable from a missing one
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        var next = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date",
            new { date = DateTime.UtcNow.AddMonths(2).ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());

        // clean up so the sandbox does not accumulate live subscriptions
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRefusedWithAReason()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await c.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }
}
