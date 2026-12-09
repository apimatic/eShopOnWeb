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
/// Runs against the real Maxio sandbox site configured in the Maxio: settings (user-secrets). Nothing is stubbed.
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

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RequiresAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Unused", monthlyPrice = 1, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);

        // staff add two plans
        string[] handles = new string[2];
        for (var i = 0; i < 2; i++)
        {
            var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan {i} {suffix}", monthlyPrice = 5.25 + i, brand = ".NET" });
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
            handles[i] = (await Json(created)).GetProperty("handle").GetString()!;
        }

        // plans are listed
        var plans = await Json(await shopper.GetAsync("api/plans"));
        StringAssert.Contains(plans.GetRawText(), handles[0]);

        // unknown plan is refused
        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // subscribe
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handles[0] });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();
        var url = $"api/subscriptions/{id}";

        // same plan again is a conflict
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handles[0] })).StatusCode);

        // page, with `paid`
        var page = await Json(await shopper.GetAsync(url));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // another user's subscription looks missing
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync(url + "/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync(url + "/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync(url + "/resume", null))).GetProperty("state").GetString());

        // cancel, switch while cancelled, restart
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync(url + "/cancel", null))).GetProperty("state").GetString());
        var switched = await shopper.PostAsJsonAsync(url + "/switch", new { planHandle = handles[1] });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handles[1], (await Json(switched)).GetProperty("planHandle").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync(url + "/restart", null))).GetProperty("state").GetString());

        // usage for a day
        var usage = await shopper.GetAsync(url + "/usage?date=" + DateTime.UtcNow.ToString("yyyy-MM-dd"));
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync(url + "/usage?date=nope")).StatusCode);

        // staff set the next billing date
        var when = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = when });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(billing)).GetProperty("nextBillingAt").GetString(), when);

        // cleanup: leave the sandbox subscription cancelled
        await shopper.PostAsync(url + "/cancel", null);
    }
}
