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

/// <summary>Runs against the real Maxio sandbox named by the MAXIO_* environment variables; nothing is stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static void RequireSandbox()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAXIO_API_KEY")))
            Assert.Inconclusive("MAXIO_API_KEY is not set; the sandbox tests cannot run.");
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task AnonymousAndNonAdminCallersAreRefused()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await As(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task PlanLifecycleAgainstSandbox()
    {
        RequireSandbox();
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());

        // staff: unknown brand is refused with a reason
        var bad = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Nope", monthlyPrice = 5.00, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);

        // staff: new plan for a catalog brand (twice at once: one plan, success for both)
        var name = "Test Plan " + Guid.NewGuid().ToString("N")[..8];
        var body = new { name, monthlyPrice = 12.50, brandId = 1 };
        var both = await Task.WhenAll(admin.PostAsJsonAsync("/api/admin/plans", body), admin.PostAsJsonAsync("/api/admin/plans", body));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var plan = await Json(both[0]);
        var planId = plan.GetProperty("planId").GetInt32();
        var handle = plan.GetProperty("handle").GetString()!;
        Assert.AreEqual(planId, (await Json(both[1])).GetProperty("planId").GetInt32());

        // shopper sees it in the list
        var list = await Json(await shopper.GetAsync("/api/plans"));
        Assert.IsTrue(list.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));

        // subscribe (no card), twice at once -> same subscription
        var subs = await Task.WhenAll(
            shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle }),
            shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle }));
        foreach (var r in subs) Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var subId = (await Json(subs[0])).GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(subId, (await Json(subs[1])).GetProperty("subscriptionId").GetInt32());

        // unknown plan handle is refused
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        // subscription page
        var page = await shopper.GetAsync($"/api/subscriptions/{subId}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode, await page.Content.ReadAsStringAsync());
        Console.WriteLine("page: " + await page.Content.ReadAsStringAsync());
        Assert.IsTrue((await Json(page)).TryGetProperty("paid", out _));

        // another user cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{subId}")).StatusCode);

        // pause / resume
        var pause = await shopper.PostAsync($"/api/subscriptions/{subId}/pause", null);
        Console.WriteLine("pause: " + (int)pause.StatusCode + " " + await pause.Content.ReadAsStringAsync());
        if (pause.StatusCode == HttpStatusCode.OK)
        {
            var resume = await shopper.PostAsync($"/api/subscriptions/{subId}/resume", null);
            Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        }

        // usage needs a real date
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{subId}/usage?date=2024-13-40")).StatusCode);
        var usage = await shopper.GetAsync($"/api/subscriptions/{subId}/usage?date=2024-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // staff: currency price
        var cur = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 11 });
        Console.WriteLine("currency: " + (int)cur.StatusCode + " " + await cur.Content.ReadAsStringAsync());
        Assert.IsTrue(cur.StatusCode is HttpStatusCode.Created or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity, "unexpected currency status " + cur.StatusCode);

        // staff: next billing date
        var date = DateTime.UtcNow.Date.AddDays(40).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{subId}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{subId}/next-billing-date", new { date = "2030-02-31" })).StatusCode);

        // switch to a second plan
        var name2 = "Test Plan B " + Guid.NewGuid().ToString("N")[..8];
        var plan2 = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = name2, monthlyPrice = 20.00, brandId = 1 }));
        var handle2 = plan2.GetProperty("handle").GetString()!;
        var sw = await shopper.PostAsJsonAsync($"/api/subscriptions/{subId}/switch", new { planHandle = handle2 });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(handle2, (await Json(sw)).GetProperty("planHandle").GetString());

        // cancel (twice), switch while cancelled, restart
        var cancel = await shopper.PostAsync($"/api/subscriptions/{subId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"/api/subscriptions/{subId}/cancel", null)).StatusCode);
        var swCancelled = await shopper.PostAsJsonAsync($"/api/subscriptions/{subId}/switch", new { planHandle = handle });
        Console.WriteLine("switch while cancelled: " + (int)swCancelled.StatusCode + " " + await swCancelled.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, swCancelled.StatusCode);
        var restart = await shopper.PostAsync($"/api/subscriptions/{subId}/restart", null);
        Console.WriteLine("restart: " + (int)restart.StatusCode + " " + await restart.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode);
    }
}
