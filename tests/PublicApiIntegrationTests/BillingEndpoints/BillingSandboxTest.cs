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
/// Runs against the real Maxio sandbox (credentials from MAXIO_* variables / user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient As(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task EndpointsRequireTheRightIdentity()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task InputIsValidatedBeforeMaxioIsCalled()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "eshop-test-bad", monthlyPrice = 5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "reason");

        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/subscriptions/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/subscriptions/1/usage?date=nope")).StatusCode);
    }

    [TestMethod]
    public async Task FullLifecycleAgainstSandbox()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");

        // 8. staff add two plans
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"eshop-test-a-{stamp}", monthlyPrice = 9.99, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = await Json(created);
        var created2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"eshop-test-b-{stamp}", monthlyPrice = 19, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created2.StatusCode, await created2.Content.ReadAsStringAsync());
        var planB = await Json(created2);
        string handleA = planA.GetProperty("handle").GetString()!, handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/plans", new { name = $"eshop-test-a-{stamp}", monthlyPrice = 9.99, brandId = 1 })).StatusCode);

        // 1. plans
        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetRawText(), handleA);

        // 9. currency price (a refusal when the site has no other currency; otherwise created)
        var cur = await admin.PostAsJsonAsync("api/admin/plans/" + planA.GetProperty("id").GetInt32() + "/currency-prices", new { currency = "EUR", price = 8.5 });
        Assert.IsTrue(cur.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict or (HttpStatusCode)422, await cur.Content.ReadAsStringAsync());

        // 2. subscribe without a card
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });   // several plans at once
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());

        // 3. subscription page; another identity cannot see it
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsTrue(page.TryGetProperty("paid", out _));
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // 4. pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());

        // 7. usage
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // 10. next billing date
        var when = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = when });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        StringAssert.Contains((await Json(nb)).GetProperty("nextBillingAt").GetString(), when);

        // 5/6. cancel, switch while cancelled, then restart rules
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        var swJson = await Json(sw);
        Assert.AreEqual(handleB, swJson.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", swJson.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
