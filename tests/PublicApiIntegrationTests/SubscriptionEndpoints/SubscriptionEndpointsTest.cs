using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox: the Maxio:* settings come from user-secrets, never from this repository.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper() => ClientFor(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<string> NewPlan(string brand = "Azure")
    {
        var name = "Test plan " + Guid.NewGuid().ToString("N")[..10];
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name, price = 4.5m, brand });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireASignedInCaller()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task PlanWithABrandOutsideTheCatalogIsRefused()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "No brand " + Guid.NewGuid(), price = 3, brand = "Not a catalog brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsTrue((await Json(response)).TryGetProperty("error", out _));
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var response = await Shopper().GetAsync("api/subscriptions/1/usage?date=10-12-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscribesSeesItAndManagesItsLifecycle()
    {
        var handleA = await NewPlan();
        var handleB = await NewPlan(".NET");
        var shopper = Shopper();

        var plans = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
        StringAssert.Contains(await plans.Content.ReadAsStringAsync(), handleA);

        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, subscribed.StatusCode, await subscribed.Content.ReadAsStringAsync());
        var id = (await Json(subscribed)).GetProperty("id").GetInt32();

        // a second plan alongside the first
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreNotEqual(id, (await Json(second)).GetProperty("id").GetInt32());

        // repeating a subscribe answers with the same subscription
        var repeat = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(id, (await Json(repeat)).GetProperty("id").GetInt32());

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind); // the first charge is still owed

        // someone else's subscription is not visible
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());

        // a cancelled subscription can still be switched to another plan
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switched)).GetProperty("planHandle").GetString());

        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // staff move the next billing date
        var date = DateTime.UtcNow.Date.AddDays(45);
        var moved = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = date.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        Assert.AreEqual(date.Date, (await Json(moved)).GetProperty("nextBillingAt").GetDateTimeOffset().Date);
    }

    [TestMethod]
    public async Task UnknownPlanAndUnknownSubscriptionAreNotFound()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/subscriptions/1")).StatusCode);
    }
}
