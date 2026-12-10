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
/// These tests call the real Maxio sandbox (credentials come from the Maxio: user-secrets);
/// nothing is stubbed. The host refuses to start when the credentials are missing.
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

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRejectShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=nope");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWithAReason()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand" });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "brand");
    }

    [TestMethod]
    public async Task PlanLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = "It A " + suffix, monthlyPrice = 3.25m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;
        var second = await admin.PostAsJsonAsync("api/admin/plans", new { name = "It B " + suffix, monthlyPrice = 4m, brandId = 2 });
        var planB = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;

        // Subscribing twice at once holds one subscription.
        var results = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }));
        foreach (var r in results) Assert.IsTrue(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var id = await Id(results[0]);
        Assert.AreEqual(id, await Id(results[1]));

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // an invoice is open

        // another user cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", await State(await shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("active", await State(await shopper.PostAsync($"api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("canceled", await State(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var body = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("active", body.GetProperty("state").GetString());
        Assert.AreEqual(planB, body.GetProperty("planHandle").GetString());

        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    private static async Task<int> Id(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

    private static async Task<string?> State(HttpResponseMessage r)
    {
        Assert.IsTrue(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString();
    }
}
