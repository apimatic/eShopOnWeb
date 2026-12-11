using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.MaxioEndpoints;

/// <summary>
/// End to end against the real Maxio sandbox (credentials come from user-secrets / environment, the same
/// <c>Maxio:</c> keys the app reads). Nothing is stubbed.
/// </summary>
[TestClass]
public class MaxioSandboxFlowTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task PlansNeedAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task RejectsBadInputWithA4xxAndAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "brand");

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var badDate = await shopper.GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var user = $"e2e-{Guid.NewGuid():N}@example.com";
        var shopper = Client(ApiTokenHelper.GetUserToken(user));
        var other = Client(ApiTokenHelper.GetUserToken($"e2e-{Guid.NewGuid():N}@example.com"));
        var tag = Guid.NewGuid().ToString("N")[..8];

        // Staff add two plans, each under a catalog brand.
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"E2E A {tag}", monthlyPrice = 12.50m, brandId = 2 }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"E2E B {tag}", monthlyPrice = 20, brand = "azure" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(1250, planA.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(2, planA.GetProperty("brandId").GetInt32());

        // A plan that already exists is refused.
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/plans", new { name = $"E2E A {tag}", monthlyPrice = 12.50m, brandId = 2 })).StatusCode);

        // The shopper sees both plans.
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // Unknown plan: refused with a reason.
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + tag })).StatusCode);

        // Subscribe to two plans at once; the same plan twice is refused.
        var subA = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var subB = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);
        var idA = subA.GetProperty("id").GetInt32();
        var idB = subB.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, idB);

        // The page shows paid; someone else's subscription is not found.
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean(), "an open invoice is owed");
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);

        // Pause / resume.
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idA}/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{idA}/resume", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // Switch plan while active.
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("plan").GetProperty("handle").GetString());

        // Cancel, then switch the canceled subscription back: they end up on the new plan.
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        var back = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, back.GetProperty("plan").GetProperty("handle").GetString());

        // Cancel and restart the other one.
        await Json(await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{idB}/restart", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idB}/restart", null)).StatusCode);

        // Usage for a day.
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("components").ValueKind);

        // Staff set the next billing date.
        var target = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date = target }), HttpStatusCode.OK);
        StringAssert.StartsWith(billed.GetProperty("nextBillingAt").GetString(), target);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // Currency price: the sandbox site defines no extra currencies, so Maxio's own rule is reported.
        var planId = planB.GetProperty("id").GetInt32();
        var currency = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 18.75m });
        Assert.IsTrue(currency.StatusCode == HttpStatusCode.OK || currency.StatusCode == HttpStatusCode.UnprocessableEntity, await currency.Content.ReadAsStringAsync());
    }
}
