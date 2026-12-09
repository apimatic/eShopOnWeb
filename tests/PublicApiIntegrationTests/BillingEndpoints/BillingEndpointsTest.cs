using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real Maxio sandbox site named by the Maxio: settings
/// (user-secrets / environment); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token = null)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansNeedAToken()
    {
        var response = await Client().GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRejectAShopper()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageRejectsAMalformedDate()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=2026-02-30");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminPlanRejectsAnUnknownBrand()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "Brandless", price = 1.5, brand = "No such brand" });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanSubscribeAndManageOnlyTheirOwnSubscription()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJsonAsync<JsonElement>("api/plans");
        var cheapest = plans.GetProperty("plans").EnumerateArray()
            .OrderBy(p => p.GetProperty("price").GetDecimal()).First();
        var handle = cheapest.GetProperty("handle").GetString();

        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.IsTrue(created.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        var sub = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsTrue(sub.TryGetProperty("paid", out _));

        // someone else cannot see it
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        var read = await client.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);

        var cancel = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var restart = await client.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode);
    }
}
