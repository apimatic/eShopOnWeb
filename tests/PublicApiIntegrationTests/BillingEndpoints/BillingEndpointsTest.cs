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
/// These run against the real Maxio sandbox (credentials come from user-secrets / the Maxio__* variables);
/// nothing about Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ShopperClient() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient AdminClient() => Client(ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var client = ShopperClient();
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlans()
    {
        var response = await ShopperClient().GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);
        Assert.IsTrue(body.GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var response = await AdminClient().PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefused()
    {
        var response = await ShopperClient().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await ShopperClient().GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotSeeSomeoneElsesSubscription()
    {
        var response = await ShopperClient().GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleEndsWhereTheShopperAsked()
    {
        var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var admin = AdminClient();
        var shopper = ShopperClient();

        // free plans: nothing is owed, so `paid` is true
        var freeCreated = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Lifecycle free " + suffix, monthlyPrice = 0, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, freeCreated.StatusCode, await freeCreated.Content.ReadAsStringAsync());
        var freeHandle = (await Json(freeCreated)).GetProperty("handle").GetString()!;
        var otherCreated = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Lifecycle other " + suffix, monthlyPrice = 0, brand = "Azure" });
        var otherHandle = (await Json(otherCreated)).GetProperty("handle").GetString()!;

        // a shopper may hold several plans; the same request twice is the same subscription
        var first = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = freeHandle });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var sub = await Json(first);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsTrue(sub.GetProperty("paid").GetBoolean());
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = freeHandle });
        Assert.AreEqual(id, (await Json(again)).GetProperty("id").GetInt32());

        async Task<JsonElement> Post(string op, object? body = null)
        {
            var r = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/{op}", body ?? new { });
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, op + ": " + await r.Content.ReadAsStringAsync());
            return await Json(r);
        }

        Assert.AreEqual("on_hold", (await Post("pause")).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Post("resume")).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Post("cancel")).GetProperty("state").GetString());
        // resuming a cancelled subscription is refused with a reason
        var refused = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/resume", new { });
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        // switching a cancelled subscription puts the shopper on the new plan
        var switched = await Post("switch", new { planHandle = otherHandle });
        Assert.AreEqual(otherHandle, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        // paused, then switched
        await Post("pause");
        var switchedBack = await Post("switch", new { planHandle = freeHandle });
        Assert.AreEqual(freeHandle, switchedBack.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switchedBack.GetProperty("state").GetString());

        // staff: the subscriber is billed on the chosen date
        var date = DateTime.UtcNow.Date.AddDays(40);
        var nextBilling = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = date.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, nextBilling.StatusCode, await nextBilling.Content.ReadAsStringAsync());
        var shown = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsTrue(shown.GetProperty("nextBillingAt").GetString()!.StartsWith(date.ToString("yyyy-MM-dd")) || shown.GetProperty("currentPeriodEndsAt").GetString()!.StartsWith(date.ToString("yyyy-MM-dd")));

        var pastDate = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, pastDate.StatusCode);

        // usage on a day with nothing recorded is an empty answer, not an error
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceNeedsACurrencyTheSiteDefines()
    {
        var response = await AdminClient().PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EU", price = 3 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
