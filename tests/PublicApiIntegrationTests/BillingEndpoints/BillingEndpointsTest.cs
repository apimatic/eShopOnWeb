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

/// <summary>Runs against the Maxio sandbox (no stubs). Needs the sandbox settings (see ProgramTest).</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> NewPlan(string label, decimal price)
    {
        var name = $"Test {label} {Guid.NewGuid():N}"[..28];
        var response = await As(ApiTokenHelper.GetAdminUserToken()).PostAsJsonAsync("api/admin/plans", new { name, price, brand = "Other" });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Other" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task PlanForAnUnknownBrandIsRefused()
    {
        var response = await As(ApiTokenHelper.GetAdminUserToken()).PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 5, brand = "No such brand" });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscribesSwitchesCancelsAndRestarts()
    {
        var planA = await NewPlan("A", 9.99m);
        var planB = await NewPlan("B", 19m);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());

        var plans = await Json(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == planA));

        // Two requests at once are one subscription.
        var both = await Task.WhenAll(shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }),
                                      shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }));
        Assert.IsTrue(Array.TrueForAll(both, r => r.StatusCode == HttpStatusCode.Created));
        var first = await Json(both[0]);
        var id = first.GetProperty("id").GetInt32();
        Assert.AreEqual(id, (await Json(both[1])).GetProperty("id").GetInt32());
        Assert.IsFalse(first.GetProperty("paid").GetBoolean()); // an invoice is owed

        // Another user cannot see it.
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(ApiTokenHelper.GetAdminUserToken()).GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual((HttpStatusCode)422, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan-of-this-shop" })).StatusCode);

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(planB, (await Json(switched)).GetProperty("planHandle").GetString());

        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        Assert.IsFalse(cancelled.GetProperty("paid").GetBoolean()); // the balance owed survives cancelling

        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        // An active subscription that was never paused cannot be resumed.
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceInThePrimaryCurrencyIsRefusedWithAReason()
    {
        var plan = await NewPlan("C", 5m);
        var plans = await Json(await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans"));
        var id = plans.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == plan).GetProperty("id").GetInt32();
        var response = await As(ApiTokenHelper.GetAdminUserToken()).PostAsJsonAsync($"api/admin/plans/{id}/currency-prices", new { currency = "USD", price = 5 });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }
}
