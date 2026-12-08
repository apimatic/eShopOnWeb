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
/// Runs the billing features against the real Maxio sandbox. The credentials come from the
/// "Maxio" user-secrets of the PublicApi project; nothing here is stubbed.
/// </summary>
[TestClass]
public class BillingFlowTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task ShopperAndStaffFlow()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var shopperName = $"shopper-{suffix}@example.com";
        var shopper = Client(ApiTokenHelper.GetUserToken(shopperName));
        var other = Client(ApiTokenHelper.GetUserToken($"other-{suffix}@example.com"));

        // staff add two plans; a brand outside the catalog is refused
        var bad = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        var plain = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, plain.StatusCode);

        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 9.99, brandId = 1 }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 19.5, brandId = 2 }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.IsTrue(planA.GetProperty("brandId").GetInt32() == 1);

        // shoppers list plans (anonymous)
        var plans = await Json(await ProgramTest.NewClient.GetAsync("api/plans"), HttpStatusCode.OK);
        StringAssert.Contains(plans.GetRawText(), handleA);

        // unknown plan handle -> 422
        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);

        // subscribe, no card; a second plan at the same time
        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        var sub2 = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, sub2.GetProperty("id").GetInt32());

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // another shopper cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // usage: plans here have no metered components, so zero; a bad date is a 400
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15"), HttpStatusCode.OK);
        Assert.AreEqual(0m, usage.GetProperty("quantity").GetDecimal());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=15-01-2026")).StatusCode);

        // switch plan, cancel, switch while canceled, restart
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        var canceled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());
        var back = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, back.GetProperty("planHandle").GetString());
        Assert.AreNotEqual("canceled", back.GetProperty("state").GetString());

        // pause / resume
        var other2 = sub2.GetProperty("id").GetInt32();
        var paused = await shopper.PostAsync($"api/subscriptions/{other2}/pause", null);
        Assert.IsTrue(paused.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, await paused.Content.ReadAsStringAsync());
        if (paused.StatusCode == HttpStatusCode.OK)
            await Json(await shopper.PostAsync($"api/subscriptions/{other2}/resume", null), HttpStatusCode.OK);

        // staff next billing date; the past is refused
        var future = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var set = await admin.PutAsJsonAsync($"api/admin/subscriptions/{other2}/next-billing-date", new { date = future });
        Assert.IsTrue(set.StatusCode is HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        Assert.AreEqual((HttpStatusCode)422, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{other2}/next-billing-date", new { date = "2020-01-01" })).StatusCode);

        // currency price: a currency the site does not offer is refused
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("id").GetInt32()}/currency-prices", new { currency = "XXX", price = 5 });
        Assert.AreEqual((HttpStatusCode)422, cur.StatusCode);
    }
}
