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
/// These tests call the real Maxio sandbox (nothing is stubbed). They need the Maxio:* settings
/// (user-secrets of src/PublicApi, or environment variables Maxio__ApiKey etc.).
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

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<(string Handle, int Id)> NewPlan(string label, decimal price, int brandId)
    {
        var name = $"Test {label} {Guid.NewGuid():N}".Substring(0, 30);
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Body(response);
        Assert.AreEqual(brandId, body.GetProperty("brandId").GetInt32());
        return (body.GetProperty("handle").GetString()!, body.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2999-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromMaxio()
    {
        var (handle, _) = await NewPlan("List", 3m, 1);
        var response = await Shopper().GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await Body(response)).GetProperty("plans").EnumerateArray();
        var found = false;
        foreach (var plan in plans) found |= plan.GetProperty("handle").GetString() == handle;
        Assert.IsTrue(found, "the new plan should be listed");
    }

    [TestMethod]
    public async Task RefusesPlanWithUnknownBrand()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 3, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task RefusesUnknownPlanAndBadDates()
    {
        var shopper = Shopper();
        var response = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);

        response = await Admin().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var (alpha, _) = await NewPlan("Alpha", 4.5m, 2);
        var (beta, _) = await NewPlan("Beta", 9m, 3);
        var shopper = Shopper();

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = alpha });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Body(created)).GetProperty("id").GetInt32();

        // Owed money on a fresh invoice: not paid.
        var page = await shopper.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.IsFalse((await Body(page)).GetProperty("paid").GetBoolean());

        // Someone else's subscription is not found.
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().GetAsync($"api/subscriptions/{id}")).StatusCode);

        // Same plan twice is refused; a second plan is fine.
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = alpha })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = beta })).StatusCode);

        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));

        // Switching a cancelled subscription puts it on the new plan, active.
        var switched = await Body(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = beta }));
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual(beta, switched.GetProperty("plan").GetProperty("handle").GetString());

        Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));
        Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/restart", null)));

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);

        var next = DateTime.UtcNow.Date.AddDays(40);
        var billed = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, billed.StatusCode, await billed.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(billed)).GetProperty("nextBillingAt").GetString()!.StartsWith(next.ToString("yyyy-MM-dd")));
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("state").GetString();
    }
}
