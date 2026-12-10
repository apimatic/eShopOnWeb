using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox site (credentials come from the environment;
/// nothing is stubbed). They create a plan and a subscription on that site every run.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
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
    public async Task EndpointsRequireAuthentication()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Shopper();
        var created = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, created.StatusCode);
        var billing = await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task PlanRequestsAreRefusedWithAReason()
    {
        var admin = Admin();
        var unknownBrand = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Nope", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknownBrand.StatusCode);
        StringAssert.Contains(await unknownBrand.Content.ReadAsStringAsync(), "brand");

        var badPrice = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Nope", monthlyPrice = 0, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, badPrice.StatusCode);

        var unknownPlan = await Shopper().PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, unknownPlan.StatusCode);

        var badDate = await Shopper().GetAsync("/api/subscriptions/1/usage?date=10-12-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Admin();
        var shopper = Shopper();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // Staff add two plans for catalog brand 1.
        var planA = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Test A " + suffix, monthlyPrice = 4.50, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, planA.StatusCode, await planA.Content.ReadAsStringAsync());
        var handleA = (await Json(planA)).GetProperty("handle").GetString()!;
        var planB = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Test B " + suffix, monthlyPrice = 7, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, planB.StatusCode);
        var handleB = (await Json(planB)).GetProperty("handle").GetString()!;

        // The same plan twice is refused.
        var again = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Test A " + suffix, monthlyPrice = 4.50, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        // Shoppers see the new plans.
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        StringAssert.Contains(plans.ToString(), handleA);

        // Subscribe, with no card details.
        var subscribed = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode, await subscribed.Content.ReadAsStringAsync());
        var sub = await Json(subscribed);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a priced plan leaves an amount owing");

        // A second subscription to the same plan is refused, but another plan is fine.
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA })).StatusCode);
        var second = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());

        Assert.AreEqual("active", (await Json(await shopper.GetAsync($"/api/subscriptions/{id}"))).GetProperty("state").GetString());

        // Pause and resume.
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // Staff set the next billing date.
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        var after = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        StringAssert.StartsWith(after.GetProperty("currentPeriodEndsAt").GetString(), date);

        // Cancel, switch while cancelled, restart.
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switched)).GetProperty("planHandle").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // Usage for a day: a plan with no metered component has none to show.
        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // Someone else's (or no) subscription answers 404.
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("/api/subscriptions/1")).StatusCode);

        // The site has no extra currency enabled, so the app refuses a currency price with a reason.
        var planId = (await Json(planA)).GetProperty("id").GetInt32();
        var currency = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 4 });
        Assert.IsTrue((int)currency.StatusCode is 201 or 422, await currency.Content.ReadAsStringAsync());
    }
}
