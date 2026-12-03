using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run the real app against the Maxio sandbox named by the Maxio settings (user-secrets); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseANormalUser()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var plan = await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"monthlyPrice\":1,\"brandId\":1}"));
        var currency = await client.PostAsync("api/admin/plans/1/currency-prices", Json("{\"currency\":\"EUR\",\"price\":1}"));
        var billing = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"nextBillingDate\":\"2099-01-01\"}"));

        Assert.AreEqual(HttpStatusCode.Forbidden, plan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, currency.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromMaxio()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(body.RootElement.TryGetProperty("plans", out _));
        Assert.IsTrue(body.RootElement.TryGetProperty("truncated", out _));
    }

    [TestMethod]
    public async Task RefusesAPlanBrandThatIsNotInTheCatalog()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());

        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"Ghost\",\"monthlyPrice\":5,\"brandId\":987654}"));

        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, $"got {(int)response.StatusCode}");
    }

    [TestMethod]
    public async Task RefusesAnUnknownPlanHandle()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"no-such-plan\"}"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionTheShopperDoesNotOwnIsNotFound()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscriptions/1");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesPausesAndCancelsThroughMaxio()
    {
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var name = "Test plan " + System.Guid.NewGuid().ToString("N")[..8];

        var created = await admin.PostAsync("api/admin/plans", Json($"{{\"name\":\"{name}\",\"monthlyPrice\":4.5,\"brandId\":1}}"));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var plan = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var handle = plan.RootElement.GetProperty("handle").GetString();

        var listed = await shopper.GetStringAsync("api/plans");
        Assert.IsTrue(JsonDocument.Parse(listed).RootElement.GetProperty("plans").EnumerateArray()
            .Any(p => p.GetProperty("handle").GetString() == handle));

        // Two identical subscribe requests at the same moment answer with one subscription.
        var both = await Task.WhenAll(
            shopper.PostAsync("api/subscriptions", Json($"{{\"planHandle\":\"{handle}\"}}")),
            shopper.PostAsync("api/subscriptions", Json($"{{\"planHandle\":\"{handle}\"}}")));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.Created), string.Join(",", both.Select(r => (int)r.StatusCode)));
        var ids = await Task.WhenAll(both.Select(async r =>
            JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetInt32()));
        Assert.AreEqual(ids[0], ids[1]);
        var id = ids[0];

        var paused = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, paused.StatusCode);
        var resumed = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resumed.StatusCode);
        var cancelled = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);

        var page = JsonDocument.Parse(await shopper.GetStringAsync($"api/subscriptions/{id}")).RootElement;
        Assert.AreEqual("canceled", page.GetProperty("state").GetString());
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        var again = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
    }
}
