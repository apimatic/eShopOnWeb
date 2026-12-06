using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox through the real SDK (no stubs). They need the
/// Maxio:ApiKey / Maxio:Subdomain / Maxio:Environment user-secrets of the PublicApi project.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => ClientFor(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Staff => ClientFor(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var response = await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanIsRefusedWithReason()
    {
        var response = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task UsageRejectsBadDate()
    {
        var response = await Shopper.GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffCannotCreatePlanForUnknownBrand()
    {
        var response = await Staff.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        // staff add two plans
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var planA = await CreatePlanAsync($"It A {suffix}", 4.5m);
        var planB = await CreatePlanAsync($"It B {suffix}", 9m);

        // the shopper sees them
        var plans = await Shopper.GetFromJsonAsync<JsonElement>("api/plans");
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { planA, planB }, handles);

        // subscribe without card details
        var created = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(planA, sub.GetProperty("planHandle").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean()); // a paid plan with an open invoice

        // another shopper cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await Staff.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", await PostStateAsync(id, "pause"));
        Assert.AreEqual("active", await PostStateAsync(id, "resume"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        // switch while active
        Assert.AreEqual(planB, await SwitchAsync(id, planB));

        // cancel / switch while cancelled / restart
        Assert.AreEqual("canceled", await PostStateAsync(id, "cancel"));
        Assert.AreEqual(planA, await SwitchAsync(id, planA));
        Assert.AreEqual("active", await PostStateAsync(id, "restart"));

        // usage for a day is readable (empty here: these plans have no metered components)
        var usage = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // staff set the next billing date
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var set = await Staff.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await set.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("currentPeriodEndsAt").GetString(), date);

        await PostStateAsync(id, "cancel");
    }

    private static async Task<string> CreatePlanAsync(string name, decimal price)
    {
        var response = await Staff.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId = 4 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;
    }

    private static async Task<string> PostStateAsync(int id, string verb)
    {
        var response = await Shopper.PostAsync($"api/subscriptions/{id}/{verb}", null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString()!;
    }

    private static async Task<string> SwitchAsync(int id, string handle)
    {
        var response = await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString()!;
    }
}
