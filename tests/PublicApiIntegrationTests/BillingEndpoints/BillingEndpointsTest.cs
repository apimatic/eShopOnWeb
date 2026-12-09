using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox: nothing is stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> NewPlan(HttpClient admin, decimal price = 12.5m)
    {
        var name = "IT plan " + Guid.NewGuid().ToString("N")[..10];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, price, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        return (await Json(created)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task PlanMustUseACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Bad brand", price = 5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var planA = await NewPlan(admin);
        var planB = await NewPlan(admin, 20m);

        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetRawText(), planA);

        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { plan = "no-such-plan" })).StatusCode);

        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { plan = planA });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode);
        var id = (await Json(subscribed)).GetProperty("subscriptionId").GetInt32();

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { plan = planA })).StatusCode);

        // paid is false while the shopper still owes money on the subscription
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(!(page.GetProperty("balanceInCents").GetInt64() > 0), page.GetProperty("paid").GetBoolean());

        // another signed-in user cannot see or change it
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { plan = planB }));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());

        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var backToA = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { plan = planA });
        Assert.AreEqual(HttpStatusCode.OK, backToA.StatusCode);
        Assert.AreEqual(planA, (await Json(backToA)).GetProperty("planHandle").GetString());
        Assert.AreNotEqual("active", (await Json(await shopper.GetAsync($"api/subscriptions/{id}"))).GetProperty("state").GetString());

        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        var future = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = future }));
        Assert.AreEqual(future, billed.GetProperty("nextBillingDate").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=not-a-date")).StatusCode);
    }
}
