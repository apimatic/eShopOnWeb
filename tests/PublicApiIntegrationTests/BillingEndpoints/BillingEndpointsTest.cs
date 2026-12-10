using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox site configured through the Maxio: settings (user-secrets).</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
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
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSubscribesReadsAndCancels()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var plans = await client.GetFromJsonAsync<JsonElement>("api/plans");
        Assert.IsTrue(plans.GetProperty("plans").GetArrayLength() > 0);

        var bad = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode);

        var handle = plans.GetProperty("plans")[0].GetProperty("handle").GetString();
        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var sub = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("subscriptionId").GetInt32();

        var read = await client.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.AreEqual(id, read.GetProperty("subscriptionId").GetInt32());
        Assert.IsTrue(read.TryGetProperty("paid", out _));

        var cancel = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        var again = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
    }

    [TestMethod]
    public async Task AdminDoesNotOwnShopperSubscription()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
