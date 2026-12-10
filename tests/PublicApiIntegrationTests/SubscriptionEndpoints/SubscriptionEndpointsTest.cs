using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox through the app (Maxio:* settings come from user-secrets
/// or configuration). Nothing is stubbed.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireASignedInCaller()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var plan = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        var price = await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        var date = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });

        Assert.AreEqual(HttpStatusCode.Forbidden, plan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, price.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWithAReason()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Brand 9999");
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstTheSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.50m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var handle = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var plans = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));

        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode);
        var sub = await subscribed.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean());   // an invoice is owed

        var paused = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, paused.StatusCode);
        var resumed = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resumed.StatusCode);
        var again = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        var stranger = Client(ApiTokenHelper.GetAdminUserToken());
        var notYours = await stranger.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, notYours.StatusCode);

        var cancelled = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);
        var restarted = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restarted.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
