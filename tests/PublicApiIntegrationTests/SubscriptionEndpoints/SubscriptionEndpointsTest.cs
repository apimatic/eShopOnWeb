using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// These tests call the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// e.g. user-secrets). Nothing is stubbed; every subscription a test makes is cancelled again.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => As(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Staff => As(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> NewPlanHandle(string suffix = "")
    {
        var response = await Staff.PostAsJsonAsync("/api/admin/plans",
            new { name = $"IT plan {Guid.NewGuid():N}".Substring(0, 20) + suffix, monthlyPrice = 4.5m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var response = await Shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var response = await Staff.PostAsJsonAsync("/api/admin/plans", new { name = "IT no brand", monthlyPrice = 1m, brand = "No such brand" });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "catalog brands");
    }

    [TestMethod]
    public async Task SubscribeLifecycle()
    {
        var handle = await NewPlanHandle();
        var plans = await Json(await Shopper.GetAsync("/api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));

        var shopper = Shopper;
        var subscribed = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, subscribed.StatusCode);
        var id = (await Json(subscribed)).GetProperty("id").GetInt32();
        try
        {
            // a second request for the same plan is a repeat: same subscription
            var again = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle }));
            Assert.AreEqual(id, again.GetProperty("id").GetInt32());

            var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
            Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind); // a signup invoice is still open

            // another user's id looks like a missing one
            Assert.AreEqual(HttpStatusCode.NotFound, (await Staff.GetAsync($"/api/subscriptions/{id}")).StatusCode);

            Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
            Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

            var other = await NewPlanHandle(" B");
            var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = other }));
            Assert.AreEqual(other, switched.GetProperty("planHandle").GetString());

            Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
            Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

            var date = DateTime.UtcNow.AddDays(45).ToString("yyyy-MM-dd");
            var moved = await Staff.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date });
            Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode);
            Assert.AreEqual(date, (await Json(moved)).GetProperty("nextBillingDate").GetString());

            var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
            Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);
        }
        finally
        {
            await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        }
    }

    [TestMethod]
    public async Task CurrencyPriceIsRefusedWithAReasonWhenTheSiteLacksTheCurrency()
    {
        var plans = await Json(await Shopper.GetAsync("/api/plans"));
        var planId = plans.GetProperty("plans")[0].GetProperty("id").GetInt32();
        var response = await Staff.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "XXX", price = 5m });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not enabled");
    }
}
