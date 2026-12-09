using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section, i.e. user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForbiddenToShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":1}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2030-01-01\"}"))).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":9999}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var run = Guid.NewGuid().ToString("N")[..6];

        // staff add two plans
        var a = await admin.PostAsync("api/admin/plans", Json($"{{\"name\":\"IT A {run}\",\"monthlyPrice\":9.99,\"brandId\":1}}"));
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode);
        var handleA = (await Body(a)).GetProperty("handle").GetString();
        var b = await admin.PostAsync("api/admin/plans", Json($"{{\"name\":\"IT B {run}\",\"monthlyPrice\":19.5,\"brand\":\".NET\"}}"));
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode);
        var handleB = (await Body(b)).GetProperty("handle").GetString();

        // the shopper sees them
        var plans = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
        StringAssert.Contains(await plans.Content.ReadAsStringAsync(), handleA);

        // subscribe, with no card details
        var sub = await shopper.PostAsync("api/subscriptions", Json($"{{\"planHandle\":\"{handleA}\"}}"));
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode);
        var id = (await Body(sub)).GetProperty("id").GetInt32();

        // someone else's subscription is not visible
        var other = await admin.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        // owes money on a paid plan
        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // pause / resume
        Assert.AreEqual("on_hold", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // cancel, then switch the cancelled subscription, then restart
        Assert.AreEqual("canceled", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await shopper.PostAsync($"api/subscriptions/{id}/switch", Json($"{{\"planHandle\":\"{handleB}\"}}"));
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual(handleB, (await Body(switched)).GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        // usage for a day: valid date answers, a malformed one is a 400
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        // staff set the next billing date
        var date = DateTime.UtcNow.AddDays(45).ToString("yyyy-MM-dd");
        var set = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json($"{{\"date\":\"{date}\"}}"));
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode);
        StringAssert.Contains((await Body(set)).GetProperty("nextBillingAt").GetString(), date);

        // clean up: cancel what the test created
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
