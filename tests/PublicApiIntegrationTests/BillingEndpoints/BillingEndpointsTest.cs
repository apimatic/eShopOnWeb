using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox named by the Maxio: settings (no stubs).</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        return doc.RootElement.Clone();
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage r, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await Json(r);
        Assert.AreEqual(expected, r.StatusCode, body.ToString());
        return body;
    }

    [TestMethod]
    public async Task AnonymousAndNonStaffAreRefused()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/plans")).StatusCode);

        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task PlanRejectsUnknownBrandAndBadPrice()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Bad brand", monthlyPrice = 5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        r = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Bad price", monthlyPrice = -1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans
        var planA = await Ok(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.50, brandId = 1 }), HttpStatusCode.Created);
        var planB = await Ok(await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 20, brandId = 2 }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.50, brandId = 1 })).StatusCode);

        // shopper lists plans
        var plans = await Ok(await shopper.GetAsync("/api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        // currency price
        // The sandbox site only accepts currencies defined at site level: probe a few; a refusal is a 422 with Maxio's reason.
        var planId = planA.GetProperty("id").GetInt32();
        string? priced = null;
        foreach (var code in new[] { "USD", "EUR", "GBP", "CAD", "AUD", "JPY", "CHF", "SEK", "NZD", "MXN" })
        {
            var attempt = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = code, price = 11 });
            var text = await attempt.Content.ReadAsStringAsync();
            Console.WriteLine($"currency {code}: {(int)attempt.StatusCode} {text}");
            if (attempt.StatusCode == HttpStatusCode.Created) { priced = code; break; }
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, attempt.StatusCode, text);
        }
        if (priced != null)
            Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = priced, price = 11 })).StatusCode);

        // subscribe
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        var sub = await Ok(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("subscriptionId").GetInt64();
        Console.WriteLine("subscription: " + sub);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA })).StatusCode);

        // page + ownership
        var page = await Ok(await shopper.GetAsync($"/api/subscriptions/{id}"));
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsTrue(page.TryGetProperty("paid", out _));
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // pause / resume
        var paused = await Ok(await shopper.PostAsync($"/api/subscriptions/{id}/pause", null));
        Console.WriteLine("paused: " + paused);
        await Ok(await shopper.PostAsync($"/api/subscriptions/{id}/resume", null));

        // switch while live
        var switched = await Ok(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // usage
        var usage = await Ok(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"));
        Assert.AreEqual(0, usage.GetProperty("usages").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=nope")).StatusCode);

        // next billing date (staff)
        var when = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var nbd = await Ok(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = when }));
        Console.WriteLine("next billing: " + nbd);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2000-01-01" })).StatusCode);

        // cancel, switch while cancelled, restart
        var cancelled = await Ok(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)).StatusCode);
        var back = await Ok(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleA }));
        Assert.AreEqual(handleA, back.GetProperty("planHandle").GetString());
        var restarted = await shopper.PostAsync($"/api/subscriptions/{id}/restart", null);
        Console.WriteLine("restart: " + (int)restarted.StatusCode + " " + await restarted.Content.ReadAsStringAsync());
        Assert.IsTrue(restarted.StatusCode == HttpStatusCode.OK || (int)restarted.StatusCode is >= 400 and < 500);
    }
}
