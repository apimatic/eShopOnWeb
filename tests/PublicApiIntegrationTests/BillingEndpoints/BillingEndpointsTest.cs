using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests call the real Maxio sandbox through the application (nothing is stubbed). They need the
/// Maxio:* settings, which come from user-secrets or environment variables, never from a file.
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

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task BillingRoutesRequireSignIn()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Shopper;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsABrandFromTheCatalogAndAValidPrice()
    {
        var admin = Admin;
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "Ghost", price = 1, brandId = 99999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "Neg", price = -1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { price = 1, brandId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAWellFormedDate()
    {
        var response = await Shopper.GetAsync("api/subscriptions/1/usage?date=2026-02-30");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanRunASubscriptionThroughItsLife()
    {
        var shopper = Shopper;

        var plansResponse = await shopper.GetAsync("api/plans");
        plansResponse.EnsureSuccessStatusCode();
        var plans = (await plansResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plans");
        Assert.IsTrue(plans.GetArrayLength() >= 2, "the sandbox needs at least two plans");
        var handleA = plans[0].GetProperty("handle").GetString()!;
        var handleB = plans[1].GetProperty("handle").GetString()!;

        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan-we-offer" })).StatusCode);

        // A second live subscription to the same plan is refused (409); a different plan is fine.
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        if (created.StatusCode == HttpStatusCode.Conflict)
        {
            created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
            (handleA, handleB) = (handleB, handleA);
        }
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());

        try
        {
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);
            var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
            Assert.AreEqual(JsonValueKind.False, page.GetProperty("subscription").GetProperty("paid").ValueKind); // the signup invoice is unpaid

            // Someone else's view of it is a 404.
            Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

            // Pause and resume.
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
            Assert.AreEqual("on_hold", await State(shopper.PostAsync($"api/subscriptions/{id}/pause", null)));
            Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/resume", null)));

            // Switch, cancel, switch while canceled, restart.
            Assert.AreEqual(handleB, await Handle(shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB })));
            Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));
            Assert.AreEqual(handleA, await Handle(shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA })));
            Assert.AreEqual("active", await State(shopper.GetAsync($"api/subscriptions/{id}")));
            Assert.AreEqual("canceled", await State(shopper.PostAsync($"api/subscriptions/{id}/cancel", null)));
            Assert.AreEqual("active", await State(shopper.PostAsync($"api/subscriptions/{id}/restart", null)));

            // Usage on a day.
            var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
            Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

            // Staff set the next billing date.
            var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
            var set = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
            Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
            var nextBilling = (await set.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nextBillingAt").GetDateTimeOffset();
            Assert.AreEqual(date, nextBilling.ToString("yyyy-MM-dd"));
        }
        finally
        {
            await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        }
    }

    private static async Task<string> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").GetProperty("state").GetString()!;
    }

    private static async Task<string> Handle(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").GetProperty("planHandle").GetString()!;
    }
}
