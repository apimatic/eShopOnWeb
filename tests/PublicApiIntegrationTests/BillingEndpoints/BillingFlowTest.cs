using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox site configured through the Maxio: settings (user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingFlowTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> CreatePlan(HttpClient admin, string name, decimal price)
    {
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name, price, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return await Json(r);
    }

    [TestMethod]
    public async Task EndpointsRequireAuthenticationAndRole()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task AdminRejectsUnknownBrand()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        var planA = await CreatePlan(admin, $"Test A {tag}", 12.50m);
        var planB = await CreatePlan(admin, $"Test B {tag}", 20m);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        // plans list shows both
        var list = await Json(await shopper.GetAsync("api/plans"));
        var handles = list.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // unknown plan refused
        var bad = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "does-not-exist" });
        Assert.AreEqual(HttpStatusCode.NotFound, bad.StatusCode);

        // subscribe to both (several at once)
        var s1 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, s1.StatusCode, await s1.Content.ReadAsStringAsync());
        var sub1 = await Json(s1);
        var id1 = sub1.GetProperty("subscriptionId").GetInt32();
        var s2 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, s2.StatusCode, await s2.Content.ReadAsStringAsync());
        var id2 = (await Json(s2)).GetProperty("subscriptionId").GetInt32();
        Assert.AreNotEqual(id1, id2);

        // another shopper (admin) cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id1}")).StatusCode);

        // page with paid flag
        var page = await shopper.GetAsync($"api/subscriptions/{id1}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode, await page.Content.ReadAsStringAsync());
        var dto = await Json(page);
        Assert.IsTrue(dto.TryGetProperty("paid", out _));

        // usage for a day: valid and invalid date
        var usage = await shopper.GetAsync($"api/subscriptions/{id1}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id1}/usage?date=nope")).StatusCode);

        // switch while active
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id1}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(sw)).GetProperty("planHandle").GetString());

        // cancel, switch while canceled, restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{id1}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        var swc = await shopper.PostAsJsonAsync($"api/subscriptions/{id1}/switch", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, swc.StatusCode, await swc.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id2}/restart", null)).StatusCode);
        var restart = await shopper.PostAsync($"api/subscriptions/{id1}/restart", null);
        Assert.IsTrue(restart.StatusCode == HttpStatusCode.OK || (int)restart.StatusCode is >= 400 and < 500,
            await restart.Content.ReadAsStringAsync());

        // next billing date (staff)
        var date = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id2}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());

        // pause / resume (Maxio may refuse with a reason; never a 5xx)
        var pause = await shopper.PostAsync($"api/subscriptions/{id2}/pause", null);
        Assert.IsTrue((int)pause.StatusCode < 500, await pause.Content.ReadAsStringAsync());
        if (pause.StatusCode == HttpStatusCode.OK)
        {
            var resume = await shopper.PostAsync($"api/subscriptions/{id2}/resume", null);
            Assert.IsTrue((int)resume.StatusCode < 500, await resume.Content.ReadAsStringAsync());
        }

        // currency price: primary currency refused with 4xx and a reason
        var cp = await admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("planId").GetInt32()}/currency-prices",
            new { currency = "USD", price = 10 });
        Assert.IsTrue((int)cp.StatusCode is >= 400 and < 500, await cp.Content.ReadAsStringAsync());

        // cleanup
        await shopper.PostAsync($"api/subscriptions/{id2}/cancel", null);
        await shopper.PostAsync($"api/subscriptions/{id1}/cancel", null);
    }
}
