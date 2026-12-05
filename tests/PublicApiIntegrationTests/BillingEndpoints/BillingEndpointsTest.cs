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

/// <summary>
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section, i.e. user-secrets).
/// Nothing about Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string username = "demouser@microsoft.com", bool admin = false)
    {
        var client = ProgramTest.NewClient;
        var token = admin ? ApiTokenHelper.GetAdminUserToken() : ApiTokenHelper.CreateToken(username, new string[] { });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task BillingRoutesRequireAuthentication()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Client();
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { nextBillingDate = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWithAReason()
    {
        var r = await Client(admin: true).PostAsJsonAsync("api/admin/plans", new { name = "Brandless", monthlyPrice = 3, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        StringAssert.Contains((await Json(r)).GetProperty("Message").GetString(), "brand");
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var admin = Client(admin: true);
        var shopper = Client();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var a = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var planA = (await Json(a)).GetProperty("handle").GetString()!;
        var b = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 8, brand = ".NET" });
        var planB = (await Json(b)).GetProperty("handle").GetString()!;

        var plans = await Json(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.EnumerateArray().Any(p => p.GetProperty("handle").GetString() == planA));

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        var dup = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(planA, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // the initial invoice is still owed

        // someone else cannot see it
        var other = await Client("other@microsoft.com").GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());

        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(planB, (await Json(sw)).GetProperty("planHandle").GetString());

        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual("active", (await Json(restart)).GetProperty("state").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        var when = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = when });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(nbd)).GetProperty("nextBillingDate").GetString(), when);

        // clean up what the test created in the sandbox
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
