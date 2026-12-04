using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.MaxioEndpoints;

/// <summary>
/// End-to-end against the real Maxio sandbox (no stubbing). Credentials come from the Maxio:* settings
/// (user-secrets or environment); the host refuses to start without them.
/// </summary>
[TestClass]
public class SubscriptionBillingTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { nextBillingDate = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanForUnknownBrandIsRefusedWithAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 3, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "brand");
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..6];

        var created = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test plan {suffix} A", monthlyPrice = 7.25m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var handleA = (await Json(created)).GetProperty("handle").GetString()!;
        var createdB = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test plan {suffix} B", monthlyPrice = 9m, brandId = 2 });
        var handleB = (await Json(createdB)).GetProperty("handle").GetString()!;

        var plans = await Json(await shopper.GetAsync("api/plans"));
        var listed = plans.GetProperty("plans").EnumerateArray();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(listed, p => p.GetProperty("handle").GetString()!)));

        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await Json(sub)).GetProperty("id").GetInt32();

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

        // someone else's subscription is not visible
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());

        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { nextBillingDate = date });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(billing)).GetProperty("currentPeriodEndsAt").GetString(), date);

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null); // leave the sandbox tidy
    }
}
