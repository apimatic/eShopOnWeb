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
/// Runs against the real Maxio sandbox (credentials from the Maxio: configuration section, i.e. user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Array, doc.RootElement.GetProperty("plans").ValueKind);
    }

    [TestMethod]
    public async Task NewPlanWithUnknownBrandIsRefused()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 5, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToUnknownPlanIsRefused()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionOfSomeoneElseIsNotFound()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateInThePastIsRefused()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FullLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        var a = await (await admin.PostAsJsonAsync("api/admin/plans", new { name = $"It A {tag}", price = 9.99, brand = "Azure" })).Content.ReadFromJsonAsync<JsonElement>();
        var b = await (await admin.PostAsJsonAsync("api/admin/plans", new { name = $"It B {tag}", price = 19.5, brand = ".NET" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("Azure", a.GetProperty("brand").GetString());

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = a.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // the first invoice is still owed

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = b.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        var after = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(b.GetProperty("handle").GetString(), after.GetProperty("planHandle").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
