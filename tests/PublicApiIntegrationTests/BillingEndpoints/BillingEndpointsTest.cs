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
/// These run against the real Maxio sandbox (nothing is stubbed). The Maxio: settings come from user-secrets
/// (or Maxio__* environment variables); the host refuses to start without them.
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

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseAShopper()
    {
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanForAnUnknownBrandIsRefusedWithAReason()
    {
        var staff = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await staff.PostAsJsonAsync("api/admin/plans", new { name = "No brand", price = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "brand");
    }

    [TestMethod]
    public async Task ShopperCanSubscribeAndManageASubscriptionOfTheirOwn()
    {
        var staff = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var name = "Test plan " + Guid.NewGuid().ToString("N")[..8];
        var created = await staff.PostAsJsonAsync("api/admin/plans", new { name, price = 9.99m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = (await Json(created)).GetProperty("plan");
        var handle = plan.GetProperty("handle").GetString();
        Assert.AreEqual(9.99m, plan.GetProperty("price").GetDecimal());

        var plans = await Json(await shopper.GetAsync("api/plans"));
        var offered = false;
        foreach (var p in plans.GetProperty("plans").EnumerateArray())
            offered |= p.GetProperty("handle").GetString() == handle;
        Assert.IsTrue(offered);

        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode, await subscribed.Content.ReadAsStringAsync());
        var id = (await Json(subscribed)).GetProperty("subscription").GetProperty("subscriptionId").GetInt32();

        // the same intent again is the same subscription
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Json(again)).GetProperty("subscription").GetProperty("subscriptionId").GetInt32());

        // they owe the first charge, so the subscription is not paid
        var page = (await Json(await shopper.GetAsync($"api/subscriptions/{id}"))).GetProperty("subscription");
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind);

        // somebody else's subscription is not revealed
        Assert.AreEqual(HttpStatusCode.NotFound, (await staff.GetAsync($"api/subscriptions/{id}")).StatusCode);

        foreach (var (action, state) in new[] { ("pause", "on_hold"), ("resume", "active"), ("cancel", "canceled"), ("restart", "active") })
        {
            var response = await shopper.PostAsync($"api/subscriptions/{id}/{action}", null);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, action + ": " + await response.Content.ReadAsStringAsync());
            Assert.AreEqual(state, (await Json(response)).GetProperty("subscription").GetProperty("state").GetString());
        }

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        var next = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var moved = await staff.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(moved)).GetProperty("subscription").GetProperty("nextBillingAt").GetString(), next);
    }
}
