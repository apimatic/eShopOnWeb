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
/// Runs against the real Maxio sandbox (credentials come from the PublicApi user-secrets: Maxio:ApiKey,
/// Maxio:Subdomain, Maxio:Environment). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task EveryRouteRequiresAToken()
    {
        var c = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/subscriptions/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("api/admin/plans", new { })).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenToShoppers()
    {
        var c = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task BadInputIsA4xxWithAReason()
    {
        var shopper = Shopper();
        var r = await shopper.GetAsync("api/subscriptions/abc");
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "subscriptionId");

        r = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);

        r = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "not a brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "Azure");
    }

    [TestMethod]
    public async Task PlanLifecycleAgainstSandbox()
    {
        var admin = Admin();
        var shopper = Shopper();
        var name = "It" + Guid.NewGuid().ToString("N")[..10];

        // staff add a plan under a catalog brand; repeating it answers the same plan
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.5m, brand = "azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = await Json(created);
        var handle = plan.GetProperty("handle").GetString()!;
        Assert.AreEqual(750, plan.GetProperty("priceInCents").GetInt32());
        var again = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.5m, brand = "azure" }));
        Assert.AreEqual(plan.GetProperty("id").GetInt32(), again.GetProperty("id").GetInt32());
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 9m, brand = "azure" })).StatusCode);

        // the shopper sees it in the plan list
        StringAssert.Contains(await shopper.GetStringAsync("api/plans"), handle);

        // subscribe (twice at once -> one subscription)
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }));
        foreach (var b in both) Assert.AreEqual(HttpStatusCode.Created, b.StatusCode);
        var sub = await Json(both[0]);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(id, (await Json(both[1])).GetProperty("id").GetInt32());

        // page with `paid`, ownership
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind); // the signup charge is owed
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        async Task<string> State(HttpResponseMessage r)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            return (await Json(r)).GetProperty("state").GetString()!;
        }

        Assert.AreEqual("on_hold", await State(await shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("on_hold", await State(await shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("active", await State(await shopper.PostAsync($"api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("canceled", await State(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));

        // switch a cancelled subscription: it ends up active on the new plan
        var other = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = name + "B", monthlyPrice = 3m, brand = "azure" }));
        var otherHandle = other.GetProperty("handle").GetString()!;
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = otherHandle }));
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual(otherHandle, switched.GetProperty("planHandle").GetString());

        Assert.AreEqual("canceled", await State(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));
        Assert.AreEqual("active", await State(await shopper.PostAsync($"api/subscriptions/{id}/restart", null)));

        // usage for a day
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-12-10");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date
        var when = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var nbd = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = when }));
        Assert.AreEqual(when, nbd.GetProperty("nextBillingDate").GetString());
        StringAssert.StartsWith(nbd.GetProperty("currentPeriodEndsAt").GetString(), when);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" })).StatusCode);

        // tidy up the sandbox
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
