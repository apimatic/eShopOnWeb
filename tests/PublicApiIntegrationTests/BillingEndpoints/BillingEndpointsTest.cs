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

/// <summary>
/// These tests talk to the Maxio sandbox; its settings come from the Maxio: configuration section
/// (user-secrets of the PublicApi project).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var name = "Itest " + Guid.NewGuid().ToString("N")[..8];

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 7.25, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var handle = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(handle));

        var plans = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handle));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        var subscribed = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode);
        var sub = await subscribed.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean()); // the shopper owes the first month
        var path = $"api/subscriptions/{id}";

        // not the owner
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync(path)).StatusCode);

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"{path}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"{path}/pause", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"{path}/resume", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"{path}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"{path}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"{path}/restart", null)).StatusCode);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"{path}/usage?date=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"{path}/usage?date=2026-01-01")).StatusCode);

        // switch a cancelled subscription: it ends up active on the new plan
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"{path}/cancel", null)).StatusCode);
        var other = await admin.PostAsJsonAsync("api/admin/plans", new { name = name + " B", monthlyPrice = 9, brandId = 1 });
        var otherHandle = (await other.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        var switched = await shopper.PostAsJsonAsync($"{path}/switch", new { planHandle = otherHandle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        var after = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(otherHandle, after.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", after.GetProperty("state").GetString());

        // staff move the next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode);
        var next = (await moved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nextBillingAt").GetString();
        Assert.IsTrue(next!.StartsWith(date), $"{next} should start with {date}");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }
}
