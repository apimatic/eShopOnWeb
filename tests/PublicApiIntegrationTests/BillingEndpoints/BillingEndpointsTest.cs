using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox site configured through the MAXIO_* environment variables.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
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
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanRunASubscriptionThroughItsLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        var planA = await CreatePlan(admin, $"It A {tag}", 4.5m, 1);
        var planB = await CreatePlan(admin, $"It B {tag}", 9m, 2);

        var plans = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        StringAssert.Contains(plans.ToString(), planA.GetProperty("handle").GetString());

        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan-" + tag });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var sub = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a signup charge is owed until paid");

        // the same request twice is one subscription
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.GetProperty("handle").GetString() });
        Assert.AreEqual(id, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscriptionId").GetInt32());

        // somebody else's subscription looks like a missing one
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual(planB.GetProperty("planId").GetInt32(), (await switched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planId").GetInt32());

        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/restart", null)));

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=15-01-2026")).StatusCode);

        var next = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // the sandbox site defines no second currency, so Maxio itself cannot take one
        var price = await admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("planId").GetInt32()}/currency-prices", new { currency = "EUR", price = 4 });
        Assert.AreEqual(HttpStatusCode.BadRequest, price.StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    private static async Task<JsonElement> CreatePlan(HttpClient admin, string name, decimal price, int brandId)
    {
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString();
    }
}
