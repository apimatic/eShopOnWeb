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
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section / user-secrets).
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

    private static HttpClient Shopper => ClientFor(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => ClientFor(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Shopper;
        var create = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, create.StatusCode);
        var date = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustBelongToACatalogBrand()
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 3, brand = "No Such Brand" });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var response = await Shopper.GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
    }

    [TestMethod]
    public async Task ShopperCannotSeeSomeoneElsesSubscription()
    {
        var response = await Shopper.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Admin;
        var shopper = Shopper;
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var create = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT A {suffix}", monthlyPrice = 3.5m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, create.StatusCode, await create.Content.ReadAsStringAsync());
        var planA = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        create = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT B {suffix}", monthlyPrice = 4m, brand = "Azure" });
        var planB = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var plans = await (await shopper.GetAsync("api/plans")).Content.ReadFromJsonAsync<JsonElement>();
        StringAssert.Contains(plans.GetRawText(), planA!);

        var subscribe = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, subscribe.StatusCode, await subscribe.Content.ReadAsStringAsync());
        var sub = await subscribe.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean());

        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());

        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());

        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        var switched = await sw.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        var past = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, past.StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
