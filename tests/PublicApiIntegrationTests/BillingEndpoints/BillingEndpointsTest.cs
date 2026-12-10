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

/// <summary>Runs against the real Maxio sandbox (credentials from the MAXIO_* environment variables).</summary>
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
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseAdminEndpoints()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminPlanRejectsUnknownBrandAndBadPrice()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var unknownBrand = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknownBrand.StatusCode);
        var badPrice = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1.234, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, badPrice.StatusCode);
    }

    [TestMethod]
    public async Task PlanSubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans
        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.5, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var planA = (await Json(created)).GetProperty("handle").GetString()!;
        var createdB = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 3, brandId = 2 });
        var planB = (await Json(createdB)).GetProperty("handle").GetString()!;

        // shoppers see them
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == planA));

        // subscribe, and repeat
        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.OK, sub.StatusCode);
        var subJson = await Json(sub);
        var id = subJson.GetProperty("id").GetInt32();
        Assert.AreEqual(false, subJson.GetProperty("paid").GetBoolean()); // a paid plan with an open invoice
        var again = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA }));
        Assert.AreEqual(id, again.GetProperty("id").GetInt32());

        // another shopper does not see it
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // pause / resume / cancel / switch while canceled / restart
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        // usage on a day: valid and invalid
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=nope")).StatusCode);

        // staff set the next billing date
        var next = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);

        // clean up so the sandbox does not accumulate paid subscriptions
        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }
}
