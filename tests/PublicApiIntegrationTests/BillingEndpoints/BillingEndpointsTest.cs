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
/// End-to-end tests against the Maxio sandbox (no stubs). Credentials come from the Maxio: user-secrets,
/// which the host loads in the Development environment.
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

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForbiddenToShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandAndBadDatesAnswer4xx()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var res = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, res.StatusCode);

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/subscriptions/1/usage?date=not-a-date")).StatusCode);
    }

    [TestMethod]
    public async Task PauseSwitchRestartAndStaffFeaturesAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..6];

        var a = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Cyc A {suffix}", monthlyPrice = 9m, brand = "Azure" }));
        var b = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Cyc B {suffix}", monthlyPrice = 15m, brand = ".NET" }));
        var handleA = a.GetProperty("handle").GetString();
        var handleB = b.GetProperty("handle").GetString();

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        // resume before pause is refused; pause then resume
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());

        // switch while live
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(sw)).GetProperty("planHandle").GetString());

        // staff: next billing date
        var date = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var next = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2000-01-01" })).StatusCode);

        // staff: currency price on a plan (a currency the site does not enable is refused with a reason)
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{b.GetProperty("id").GetInt32()}/currency-prices", new { currency = "XXX", price = 10 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, cur.StatusCode, await cur.Content.ReadAsStringAsync());

        // cancel then restart
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        Assert.AreNotEqual("canceled", (await Json(restart)).GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..6];

        // staff add two plans under a catalog brand
        var p1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 12.50m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, p1.StatusCode, await p1.Content.ReadAsStringAsync());
        var plan1 = await Json(p1);
        var p2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 20m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, p2.StatusCode, await p2.Content.ReadAsStringAsync());
        var plan2 = await Json(p2);

        // shoppers list them
        var list = await shopper.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        StringAssert.Contains(await list.Content.ReadAsStringAsync(), plan1.GetProperty("handle").GetString());

        // unknown plan is refused
        var bad = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "does-not-exist" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode);

        // subscribe, no card
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan1.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        // a second subscribe to the same plan is refused
        var dup = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan1.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        // a second plan at once is fine
        var other = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan2.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Created, other.StatusCode, await other.Content.ReadAsStringAsync());

        // page shows paid
        var page = await shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.IsTrue((await Json(page)).TryGetProperty("paid", out _));

        // another user cannot see it
        var stranger = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // usage for a day: no metered usage, still a well-formed answer
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());

        // switch plan
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = plan2.GetProperty("handle").GetString() });
        // the shopper already holds plan 2, so the switch is refused
        Assert.AreEqual(HttpStatusCode.Conflict, sw.StatusCode, await sw.Content.ReadAsStringAsync());

        // cancel, switch while canceled, restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var swCanceled = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = plan2.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, swCanceled.StatusCode, await swCanceled.Content.ReadAsStringAsync());
        Assert.AreEqual(plan2.GetProperty("handle").GetString(), (await Json(swCanceled)).GetProperty("planHandle").GetString());
    }
}
