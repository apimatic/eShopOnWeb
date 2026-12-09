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
/// Runs against the real Maxio sandbox (credentials come from the Maxio configuration section,
/// loaded into user-secrets or environment variables). Nothing is stubbed.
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
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotCreatePlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRejectedWithReason()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "No Such Brand Plan", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Unknown brand");
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        var plans = JsonDocument.Parse(await shopper.GetStringAsync("/api/plans")).RootElement.GetProperty("plans");
        Assert.IsTrue(plans.GetArrayLength() > 0, "the sandbox site needs at least one plan");
        var handle = plans[0].GetProperty("handle").GetString();

        var created = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetInt32();

        var got = JsonDocument.Parse(await shopper.GetStringAsync($"/api/subscriptions/{id}")).RootElement;
        Assert.AreEqual(handle, got.GetProperty("planHandle").GetString());
        Assert.IsTrue(got.TryGetProperty("paid", out _));

        var cancelled = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);
        var again = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        var restarted = await shopper.PostAsync($"/api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restarted.StatusCode, await restarted.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode); // an immediate identical request gets the first result

        // another shopper cannot see it
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        var bad = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=12/31/2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}
