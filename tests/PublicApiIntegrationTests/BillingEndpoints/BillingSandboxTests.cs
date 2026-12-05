using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs the billing endpoints against the real Maxio sandbox (settings come from the Maxio: configuration section).</summary>
[TestClass]
public class BillingSandboxTests
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var shopper = Client(ApiTokenHelper.GetTokenFor($"shopper{suffix}@example.com"));

        // staff add two plans; an unknown brand is refused
        var bad = await admin.PostAsJsonAsync("api/admin/plans", new { name = "bad" + suffix, monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        var p1 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + suffix, monthlyPrice = 5.25, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, p1.StatusCode);
        var p2 = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + suffix, monthlyPrice = 7, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, p2.StatusCode);
        var handleA = (await p1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        var handleB = (await p2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        // listed
        var plans = await (await shopper.GetAsync("api/plans")).Content.ReadAsStringAsync();
        StringAssert.Contains(plans, handleA);

        // subscribe: unknown plan is refused, known plan works, several plans can be held
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope-" + suffix })).StatusCode);
        var s1 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, s1.StatusCode);
        var s2 = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, s2.StatusCode);
        var sub = await s1.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean()); // owes the first charge

        // another shopper cannot see it
        var other = Client(ApiTokenHelper.GetTokenFor($"other{suffix}@example.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode);
        Assert.AreEqual("on_hold", (await pause.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual("active", (await resume.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        // switch, cancel, switch while cancelled, restart
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(handleB, (await sw.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual("canceled", (await cancel.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        var sw2 = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA });
        Assert.AreEqual(handleA, (await sw2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual("active", (await restart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        // usage: bad date refused, valid date answers
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-12-05")).StatusCode);

        // staff: next billing date
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2027-03-15" });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "15/03/2027" })).StatusCode);
    }
}
