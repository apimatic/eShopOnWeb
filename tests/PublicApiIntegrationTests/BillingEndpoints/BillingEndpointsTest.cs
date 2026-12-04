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
/// These run against the real Maxio sandbox (settings come from the Maxio: configuration section / user-secrets).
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
    public async Task ShopperCannotAddPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminCannotAddPlanForUnknownBrand()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        var name = "IT Plan " + Guid.NewGuid().ToString("N")[..8];
        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var plan = await created.Content.ReadFromJsonAsync<JsonElement>();
        var handle = plan.GetProperty("handle").GetString();

        // Two identical subscribe requests at once both succeed with the same subscription.
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.Created));
        var ids = (await Task.WhenAll(both.Select(r => r.Content.ReadFromJsonAsync<JsonElement>()))).Select(j => j.GetProperty("id").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        var id = ids[0];

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.AreEqual(false, page.GetProperty("paid").GetBoolean()); // a priced plan on invoice collection is owed

        // Another shopper cannot see it.
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // Switching a cancelled subscription puts the shopper on the new plan.
        var other = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        var otherHandle = other.GetProperty("plans").EnumerateArray()
            .Select(p => p.GetProperty("handle").GetString()).First(h => h != handle);
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = otherHandle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        var after = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(otherHandle, after.GetProperty("planHandle").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        var next = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode);
        var billed = await billing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(billed.GetProperty("nextBillingAt").GetString()!.StartsWith(next));
    }
}
