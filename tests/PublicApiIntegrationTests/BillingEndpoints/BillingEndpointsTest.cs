using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the real Maxio sandbox (settings come from user-secrets / environment).</summary>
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
        var response = await Client(null).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanForUnknownBrandIsRefused()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..6];

        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"IT A {suffix}", monthlyPrice = 12.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var handleA = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();
        created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"IT B {suffix}", monthlyPrice = 20, brandId = 1 });
        var handleB = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString();

        var duplicate = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"IT A {suffix}", monthlyPrice = 12.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);

        var subscribed = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, subscribed.StatusCode, await subscribed.Content.ReadAsStringAsync());
        var sub = await subscribed.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a fresh paid plan leaves a balance owed");

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        // another user never sees this subscription
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"/api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("active", await State(shopper.PostAsync($"/api/subscriptions/{id}/resume", null)));
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)));

        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var after = await switched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(handleB, after.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", after.GetProperty("state").GetString());

        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billing = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, billing.StatusCode, await billing.Content.ReadAsStringAsync());
        Assert.IsTrue((await billing.Content.ReadAsStringAsync()).Contains(date));

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=bad")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={date}")).StatusCode);
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString();
    }
}
