using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs against the Maxio sandbox: the Maxio:* settings come from user-secrets or the Maxio__* environment.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTests
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(JsonValueKind.Array, body.GetProperty("plans").ValueKind);
    }

    [TestMethod]
    public async Task PlanForABrandOutsideTheCatalogIsRefused()
    {
        var response = await As(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefused()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionOfSomeoneElseIsNotFound()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAStrictDate()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1/usage?date=05-12-2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeThenReadPauseResumeCancelRestart()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var shopper = As(ApiTokenHelper.GetNormalUserToken());

        // a fresh plan each run, so the live-duplicate rule never meets an earlier run
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name, monthlyPrice = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var handle = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var json = await sub.Content.ReadFromJsonAsync<JsonElement>();
        var id = json.GetProperty("id").GetInt32();
        Assert.IsFalse(json.GetProperty("paid").GetBoolean(), "a fresh paid plan leaves a balance owing");

        var again = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        foreach (var (step, state) in new[] { ("pause", "on_hold"), ("resume", "active"), ("cancel", "canceled"), ("restart", "active") })
        {
            var r = await shopper.PostAsync($"/api/subscriptions/{id}/{step}", null);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, step + ": " + await r.Content.ReadAsStringAsync());
            Assert.AreEqual(state, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        }

        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public void SettingsRefuseABlankKey()
    {
        var settings = new MaxioSettings { ApiKey = " ", Subdomain = "x", Environment = "US" };
        var ex = Assert.ThrowsException<InvalidOperationException>(() => settings.Validate());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
