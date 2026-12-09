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
/// These run against the real Maxio sandbox (Maxio:* settings from user-secrets or Maxio__* environment variables).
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
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.TryGetProperty("plans", out _));
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var created = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, created.StatusCode);
        var billing = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { nextBillingAt = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task PlanNeedsABrandFromTheCatalog()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var staff = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var other = Client(ApiTokenHelper.CreateTokenFor("someone.else@example.com"));

        var name = "Itest plan " + System.Guid.NewGuid().ToString("N")[..8];
        var plan = await staff.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.5, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, plan.StatusCode);
        var handle = (await plan.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var listed = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        Assert.IsTrue(listed.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode);
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual("active", (await switched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        var billed = await staff.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { nextBillingAt = "2030-03-15" });
        Assert.AreEqual(HttpStatusCode.OK, billed.StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
    }
}
