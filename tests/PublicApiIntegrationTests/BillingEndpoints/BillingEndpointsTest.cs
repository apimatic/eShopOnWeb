using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the Maxio sandbox site configured in the Maxio:* user-secrets; Maxio is not stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRejectShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r1 = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        var r2 = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r1.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, r2.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandAndUnknownPlanAreClientErrors()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var bad = await admin.PostAsJsonAsync("api/admin/plans", new { name = "NoBrand", monthlyPrice = 1, brand = "no-such-brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid() });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var id = Guid.NewGuid().ToString("N")[..8];

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT A {id}", monthlyPrice = 3.50, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var again = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT A {id}", monthlyPrice = 3.50, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var handleA = (await Body(created)).GetProperty("handle").GetString();
        var other = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT B {id}", monthlyPrice = 6, brand = ".NET" });
        var handleB = (await Body(other)).GetProperty("handle").GetString();

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var subId = (await Body(sub)).GetProperty("id").GetInt32();

        var repeat = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(subId, (await Body(repeat)).GetProperty("id").GetInt32());

        var page = await Body(await shopper.GetAsync($"api/subscriptions/{subId}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // Someone else's subscription is invisible.
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{subId}")).StatusCode);

        async Task<string> Act(string verb, object? body = null)
        {
            var r = await shopper.PostAsJsonAsync($"api/subscriptions/{subId}/{verb}", body ?? new { });
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            return (await Body(r)).GetProperty("state").GetString()!;
        }

        Assert.AreEqual("on_hold", await Act("pause"));
        Assert.AreEqual("active", await Act("resume"));
        Assert.AreEqual("canceled", await Act("cancel"));
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{subId}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual(handleB, (await Body(switched)).GetProperty("planHandle").GetString());
        Assert.AreEqual("active", await Act("restart"));

        var date = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"api/admin/subscriptions/{subId}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(billing)).GetProperty("nextBillingAt").GetString()!.StartsWith(date));

        var usage = await shopper.GetAsync($"api/subscriptions/{subId}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        var badDate = await shopper.GetAsync($"api/subscriptions/{subId}/usage?date=2026-02-30");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
    }
}
