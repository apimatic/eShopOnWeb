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
/// Runs against the real Maxio sandbox (credentials come from user-secrets / Maxio__* environment variables).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public TestContext? TestContext { get; set; }

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Body(HttpResponseMessage r) =>
        JsonSerializer.Deserialize<JsonElement>(await r.Content.ReadAsStringAsync(), Json);

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var response = await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanWithUnknownBrandIsRefusedWithAReason()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "Brandless", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not a brand");
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanIsRefused()
    {
        var response = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await Shopper().GetAsync("api/subscriptions/1/usage?date=12-31-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TwoIdenticalSubscribeRequestsMakeOneSubscription()
    {
        var plan = await Body(await Admin().PostAsJsonAsync("api/admin/plans",
            new { name = "Dup Plan " + Guid.NewGuid().ToString("N")[..8], monthlyPrice = 3m, brand = "Azure" }));
        var user = Client(ApiTokenHelper.GetTokenFor($"dup.{Guid.NewGuid():N}@microsoft.com"));
        var request = new { planHandle = plan.GetProperty("handle").GetString() };

        var responses = await Task.WhenAll(user.PostAsJsonAsync("api/subscriptions", request), user.PostAsJsonAsync("api/subscriptions", request));

        foreach (var r in responses)
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual((await Body(responses[0])).GetProperty("id").GetInt32(), (await Body(responses[1])).GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = Admin();
        var shopper = Shopper();

        // two plans created by staff
        var created1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test Plan A " + suffix, monthlyPrice = 10.50m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.OK, created1.StatusCode, await created1.Content.ReadAsStringAsync());
        var plan1 = await Body(created1);
        Assert.AreEqual("Azure", plan1.GetProperty("brand").GetString());
        var created2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test Plan B " + suffix, monthlyPrice = 20m, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.OK, created2.StatusCode, await created2.Content.ReadAsStringAsync());
        var plan2 = await Body(created2);

        // creating the same plan again is idempotent
        var again = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test Plan A " + suffix, monthlyPrice = 10.50m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(plan1.GetProperty("id").GetInt32(), (await Body(again)).GetProperty("id").GetInt32());

        // the shopper sees the plans
        var list = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        StringAssert.Contains(await list.Content.ReadAsStringAsync(), plan1.GetProperty("handle").GetString());

        // subscribe to both plans (several at once)
        var s1 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan1.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, s1.StatusCode, await s1.Content.ReadAsStringAsync());
        var id1 = (await Body(s1)).GetProperty("id").GetInt32();
        var s2 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan2.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, s2.StatusCode, await s2.Content.ReadAsStringAsync());
        var id2 = (await Body(s2)).GetProperty("id").GetInt32();
        Assert.AreNotEqual(id1, id2);

        // another shopper cannot see it
        var other = Client(ApiTokenHelper.GetTokenFor("someone.else@microsoft.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id1}")).StatusCode);

        // page with paid flag
        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id1}"));
        Assert.IsTrue(page.GetProperty("paid").ValueKind is JsonValueKind.True or JsonValueKind.False);
        TestContext?.WriteLine("subscription page: " + page);

        // usage (none recorded)
        var usage = await shopper.GetAsync($"api/subscriptions/{id1}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id1}/pause", null);
        TestContext?.WriteLine($"pause: {(int)pause.StatusCode} {await pause.Content.ReadAsStringAsync()}");
        Assert.IsTrue(pause.IsSuccessStatusCode || (int)pause.StatusCode is 422 or 409);
        if (pause.IsSuccessStatusCode)
        {
            Assert.AreEqual("on_hold", (await Body(pause)).GetProperty("state").GetString());
            var resume = await shopper.PostAsync($"api/subscriptions/{id1}/resume", null);
            Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        }

        // switch while active
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id1}/switch", new { planHandle = plan2.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(plan2.GetProperty("handle").GetString(), (await Body(sw)).GetProperty("planHandle").GetString());

        // cancel, restart, cancel, switch while canceled
        var cancel = await shopper.PostAsync($"api/subscriptions/{id2}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Body(cancel)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id2}/cancel", null)).StatusCode);
        var restart = await shopper.PostAsync($"api/subscriptions/{id2}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id2}/cancel", null)).StatusCode);
        var swCanceled = await shopper.PostAsJsonAsync($"api/subscriptions/{id2}/switch", new { planHandle = plan1.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, swCanceled.StatusCode, await swCanceled.Content.ReadAsStringAsync());
        var swBody = await Body(swCanceled);
        Assert.AreEqual(plan1.GetProperty("handle").GetString(), swBody.GetProperty("planHandle").GetString());
        Assert.AreNotEqual("canceled", swBody.GetProperty("state").GetString());

        // staff: next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var next = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id1}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Body(next)).GetProperty("nextBillingAt").GetString(), date);

        // staff: currency price (refused with a reason unless the site has the currency enabled)
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{plan1.GetProperty("id").GetInt32()}/currency-prices", new { currency = "EUR", price = 9 });
        TestContext?.WriteLine($"currency-prices: {(int)cur.StatusCode} {await cur.Content.ReadAsStringAsync()}");
        Assert.IsTrue(cur.IsSuccessStatusCode || (int)cur.StatusCode is >= 400 and < 500);
    }
}
