using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the Maxio sandbox configured through the Maxio: settings (user-secrets).</summary>
[TestClass]
public class BillingEndpointsTests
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
    public async Task StaffRoutesRejectShoppers()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribePauseResumeCancelRestart()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var plans = await shopper.GetFromJsonAsync<JsonElement>("/api/plans");
        string? handle = null;
        foreach (var plan in plans.EnumerateArray())
            if (plan.GetProperty("priceInCents").GetInt64() == 0) { handle = plan.GetProperty("handle").GetString(); break; }
        Assert.IsNotNull(handle, "the sandbox has a free plan");

        var created = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        var path = $"/api/subscriptions/{id}";

        var page = await shopper.GetFromJsonAsync<JsonElement>(path);
        Assert.IsTrue(page.GetProperty("paid").GetBoolean());

        Assert.AreEqual("on_hold", await State(shopper, $"{path}/pause"));
        Assert.AreEqual("active", await State(shopper, $"{path}/resume"));
        Assert.AreEqual("canceled", await State(shopper, $"{path}/cancel"));
        Assert.AreEqual("active", await State(shopper, $"{path}/restart"));

        // Another user cannot see it.
        var other = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync(path);
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
    }

    private static async Task<string?> State(HttpClient client, string path)
    {
        var response = await client.PostAsync(path, null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString();
    }
}
