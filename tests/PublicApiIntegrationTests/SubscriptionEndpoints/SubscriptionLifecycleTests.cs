using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox configured through the Maxio: settings (user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class SubscriptionLifecycleTests
{
    private static HttpClient As(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var r = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRejectShoppers()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanAndBadInputAreRefusedWithAReason()
    {
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var admin = As(ApiTokenHelper.GetAdminUserToken());

        var r = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        StringAssert.Contains((await Json(r)).GetProperty("Message").GetString(), "not a plan");

        r = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Bad Brand", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);

        r = await shopper.GetAsync("/api/subscriptions/1/usage?date=not-a-date");
        Assert.IsTrue(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task ShopperCanRunASubscriptionThroughItsLifecycle()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var other = As(ApiTokenHelper.GetAdminUserToken()); // another identity than the shopper

        string Name(string s) => $"It {s} {Guid.NewGuid():N}"[..24];
        var r = await admin.PostAsJsonAsync("/api/admin/plans", new { name = Name("A"), monthlyPrice = 4.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var planA = (await Json(r)).GetProperty("handle").GetString()!;
        r = await admin.PostAsJsonAsync("/api/admin/plans", new { name = Name("B"), monthlyPrice = 9, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var planB = (await Json(r)).GetProperty("handle").GetString()!;

        r = await shopper.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), planA);

        r = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var id = (await Json(r)).GetProperty("id").GetInt32();

        r = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Conflict, r.StatusCode);

        r = await shopper.GetAsync($"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        Assert.IsTrue((await Json(r)).TryGetProperty("paid", out _));

        r = await other.GetAsync($"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);

        r = await shopper.PostAsync($"/api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual("on_hold", (await Json(r)).GetProperty("state").GetString());
        r = await shopper.PostAsync($"/api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await Json(r)).GetProperty("state").GetString());

        r = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await Json(r)).GetProperty("state").GetString());

        r = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var sw = await Json(r);
        Assert.AreEqual("active", sw.GetProperty("state").GetString());
        Assert.AreEqual(planB, sw.GetProperty("planHandle").GetString());

        r = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        r = await shopper.PostAsync($"/api/subscriptions/{id}/restart", null);
        Assert.AreEqual("active", (await Json(r)).GetProperty("state").GetString());

        var day = DateTime.UtcNow.ToString("yyyy-MM-dd");
        r = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={day}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());

        var next = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        r = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(r)).GetProperty("nextBillingDate").GetString(), next);
    }
}
