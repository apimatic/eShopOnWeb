using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.MaxioEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox configured through the "Maxio:" settings (user-secrets);
/// nothing is stubbed.
/// </summary>
[TestClass]
public class MaxioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForbiddenToShoppers()
    {
        var shopper = Shopper();
        var body = JsonContent.Create(new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/admin/plans", body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/admin/plans/1/currency-prices", JsonContent.Create(new { currency = "EUR", price = 1 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsync("api/admin/subscriptions/1/next-billing-date", JsonContent.Create(new { date = "2030-01-01" }))).StatusCode);
    }

    [TestMethod]
    public async Task ListsOnlyOfferedPlans()
    {
        var response = await Shopper().GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        var plans = (await Json(response)).GetProperty("plans");
        Assert.IsTrue(plans.GetArrayLength() > 0);
        foreach (var plan in plans.EnumerateArray())
        {
            Assert.IsTrue(plan.GetProperty("brandId").GetInt32() > 0);
            Assert.IsFalse(string.IsNullOrEmpty(plan.GetProperty("handle").GetString()));
        }
    }

    [TestMethod]
    public async Task SubscribingToAnUnlistedPlanIsRefusedWithAReason()
    {
        var response = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(string.IsNullOrEmpty((await Json(response)).GetProperty("message").GetString()));
    }

    [TestMethod]
    public async Task AnotherShoppersOrUnknownSubscriptionIsNotFound()
    {
        var response = await Shopper().GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/subscriptions/1/usage")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/subscriptions/1/usage?date=7-12-2026")).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustBelongToACatalogBrand()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "Orphan", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateMustBeInTheFuture()
    {
        var response = await Admin().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2020-01-01" });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var shopper = Shopper();
        var admin = Admin();

        // staff add plans under a catalog brand; a repeated name is refused
        var name = "Lifecycle " + Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var handle = (await Json(created)).GetProperty("handle").GetString();
        var repeat = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, repeat.StatusCode);

        var other = "Lifecycle B " + Guid.NewGuid().ToString("N")[..8];
        var createdB = await admin.PostAsJsonAsync("api/admin/plans", new { name = other, monthlyPrice = 9, brandId = 1 });
        var handleB = (await Json(createdB)).GetProperty("handle").GetString();

        // the shopper subscribes; a repeat is refused
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict,
            (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle })).StatusCode);

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // pause / resume
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        // cancel, then switch the cancelled subscription, then restart it
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switched)).GetProperty("planHandle").GetString());
        var restarted = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restarted.StatusCode, await restarted.Content.ReadAsStringAsync());

        // a day's usage can be read (nothing is recorded on a fresh subscription)
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // staff move the billing date
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        Assert.AreEqual(date, (await Json(billing)).GetProperty("nextBillingDate").GetString());

        // leave nothing active in the sandbox
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
