using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the Maxio sandbox configured through the MAXIO_* environment variables.</summary>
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
    public async Task AdminRoutesRejectShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanBrandMustBeInTheCatalog()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 1, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 4.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var planA = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 6, brand = "Azure" });
        var planB = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var plans = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == planA));

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind); // the first invoice is still owed

        // Another shopper (the administrator account) cannot see it.
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var body = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(planB, body.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", body.GetProperty("state").GetString());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-01")).StatusCode);
    }
}
