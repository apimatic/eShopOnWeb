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
/// Talks to the real Maxio sandbox through the app (Maxio:* settings come from user-secrets or Maxio__* environment variables).
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task ShopperRoutesRequireSignIn()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task AdminPlanWithUnknownBrandIsRefusedBeforeMaxio()
    {
        var c = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await c.PostAsJsonAsync("api/admin/plans", new { name = "Nope " + Guid.NewGuid().ToString("N")[..6], price = 3, brand = "No such brand" });
        Assert.AreEqual((HttpStatusCode)422, r.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRefused()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual((HttpStatusCode)422, r.StatusCode);
    }

    [TestMethod]
    public async Task SomeoneElsesOrUnknownSubscriptionIs404()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.GetAsync("api/subscriptions/999999999");
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
    }

    [TestMethod]
    public async Task PlanToSubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        string Show(string step, HttpResponseMessage r, string body) { Console.WriteLine($"{step}: {(int)r.StatusCode} {body}"); return body; }

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Sandbox Plan " + tag, price = 12.5, brand = "Azure" });
        var createdBody = Show("create plan", created, await created.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, createdBody);
        var plan = JsonDocument.Parse(createdBody).RootElement;
        var handle = plan.GetProperty("handle").GetString()!;
        var planId = plan.GetProperty("id").GetInt32();

        var list = await shopper.GetAsync("api/plans");
        var listBody = Show("list plans", list, await list.Content.ReadAsStringAsync());
        Assert.IsTrue(listBody.Contains(handle));

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        var subBody = Show("subscribe", sub, await sub.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, subBody);
        var id = JsonDocument.Parse(subBody).RootElement.GetProperty("subscriptionId").GetInt32();

        var dup = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        var get = await shopper.GetAsync($"api/subscriptions/{id}");
        Show("get", get, await get.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, get.StatusCode);

        // another shopper (admin identity) cannot see it
        var other = await admin.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Show("usage", usage, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=31-12-2026")).StatusCode);

        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 11.25 });
        Show("currency", cur, await cur.Content.ReadAsStringAsync());

        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd") });
        Show("next billing", nbd, await nbd.Content.ReadAsStringAsync());

        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Show("pause", pause, await pause.Content.ReadAsStringAsync());
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Show("resume", resume, await resume.Content.ReadAsStringAsync());

        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Show("cancel", cancel, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);

        var second = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Sandbox Other " + tag, price = 20, brand = "Azure" });
        var secondHandle = JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement.GetProperty("handle").GetString()!;
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = secondHandle });
        Show("switch cancelled", sw, await sw.Content.ReadAsStringAsync());

        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Show("restart", restart, await restart.Content.ReadAsStringAsync());
    }
}
