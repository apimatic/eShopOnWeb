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
/// Runs against the real Maxio sandbox (credentials from the MAXIO_* environment variables). Nothing is stubbed.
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

    private static void RequireSandbox()
    {
        if (!ProgramTest.MaxioConfigured) Assert.Inconclusive("MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN are not set.");
    }

    [TestMethod]
    public async Task PlansNeedAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminEndpointsRefuseShoppers()
    {
        var shopper = Shopper();
        var r1 = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        var r2 = await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        var r3 = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r1.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, r2.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, r3.StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRefusesAnUnknownBrand()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromMaxio()
    {
        RequireSandbox();
        var response = await Shopper().GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(JsonValueKind.Array, body.GetProperty("plans").ValueKind);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        RequireSandbox();
        var name = "T" + Guid.NewGuid().ToString("N")[..8];
        var created = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 3.5, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var handle = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var shopper = Shopper();
        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        // a repeat is the same subscription
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual((await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32(), id);

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.IsTrue(page.GetProperty("paid").ValueKind is JsonValueKind.True or JsonValueKind.False);

        // someone else's subscription is not found
        var other = await Admin().GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        var badResume = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.IsTrue((int)badResume.StatusCode is 200 or 409);

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-01");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        var badDate = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
    }
}
