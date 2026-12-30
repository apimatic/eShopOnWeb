using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.Billing;

/// <summary>
/// Runs against the real Maxio sandbox site (settings come from the Maxio: configuration section,
/// i.e. user-secrets). Nothing in Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token != null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AddPlanRefusesBrandOutsideTheCatalog()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "No brand", price = 1, brand = "Not a brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        // staff add a plan under a catalog brand
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "IT " + Guid.NewGuid().ToString("N")[..6], price = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var handle = (await Json(created)).GetProperty("handle").GetString();

        // the shopper sees it and subscribes; a repeat answers with the same subscription
        var plans = await Json(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode);
        var id = (await Json(sub)).GetProperty("id").GetInt32();
        var again = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }));
        Assert.AreEqual(id, again.GetProperty("id").GetInt32());

        // owner sees it, with paid=false (an invoice is owed); someone else gets 404
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume / cancel / restart
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // usage for a day: valid shape, bad date refused
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        // staff set the next billing date
        var when = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var set = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = when });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode);
        Assert.IsTrue((await Json(set)).GetProperty("nextBillingAt").GetString()!.StartsWith(when));

        // leave nothing live behind
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
