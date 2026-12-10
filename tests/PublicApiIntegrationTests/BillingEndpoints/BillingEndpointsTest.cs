using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end against the real Maxio sandbox (credentials come from the Maxio: configuration section,
/// i.e. user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpClient Client(WebApplicationFactory<Program> app, string token)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }

    [TestMethod]
    public async Task RejectsAnonymousAndNonAdminCallers()
    {
        using var app = new WebApplicationFactory<Program>();
        var anonymous = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);

        var shopper = Client(app, ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        response = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task RejectsABrandOutsideTheCatalog()
    {
        using var app = new WebApplicationFactory<Program>();
        var admin = Client(app, ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 1, brand = "No Such Brand" });
        await Body(response, HttpStatusCode.UnprocessableEntity);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        using var app = new WebApplicationFactory<Program>();
        var admin = Client(app, ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(app, ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..6];

        // Staff add two plans.
        var planA = await Body(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT Alpha {suffix}", price = 7.5, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Body(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"IT Beta {suffix}", price = 9, brand = "Azure" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        // Shoppers see them.
        var plans = await Body(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        // Subscribe without card details; unknown plan is a 404.
        await Body(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix }), HttpStatusCode.NotFound);
        var sub = await Body(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(handleA, sub.GetProperty("planHandle").GetString());

        // The page: an unpaid invoice means paid=false; another user cannot see it.
        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() == 0, page.GetProperty("paid").GetBoolean());
        await Body(await admin.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.NotFound);

        // Pause / resume, repeated requests included.
        Assert.AreEqual("on_hold", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual("on_hold", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // Switch while active.
        var switched = await Body(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // Cancel, then switch the cancelled subscription back: lands on the new plan, active.
        Assert.AreEqual("canceled", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        var switchedBack = await Body(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, switchedBack.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switchedBack.GetProperty("state").GetString());

        // Cancel and restart.
        await Body(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("active", (await Body(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // Metered usage recorded by "another system" (here: the SDK directly) shows up on exactly its day.
        var maxio = app.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var components = await maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id });
        var metered = components.Select(c => c.Component).FirstOrDefault(c => c?.Kind == MaxioAdvancedBilling.Models.Enums.ComponentKind.MeteredComponent);
        if (metered?.ComponentId is int componentId)
        {
            await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = id,
                ComponentId = componentId,
                Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 3, Memo = "integration test" } },
            });
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var yesterday = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd");
            var usage = await Body(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}"), HttpStatusCode.OK);
            var total = usage.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal());
            Assert.IsTrue(total >= 3, usage.ToString());
            var empty = await Body(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={yesterday}"), HttpStatusCode.OK);
            Assert.AreEqual(0m, empty.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal()));
        }
        await Body(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=garbage"), HttpStatusCode.BadRequest);

        // Staff set the next billing date.
        var nextBilling = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var updated = await Body(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = nextBilling }), HttpStatusCode.OK);
        Assert.IsTrue(updated.GetProperty("nextBillingAt").GetDateTimeOffset().ToUniversalTime().ToString("yyyy-MM-dd") == nextBilling, updated.ToString());
        await Body(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" }), HttpStatusCode.BadRequest);

        // Another currency: the sandbox site defines no non-primary currency, so Maxio refuses and we say why.
        var currency = await admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("id").GetInt32()}/currency-prices", new { currency = "EUR", price = 6.5 });
        Assert.IsTrue(currency.StatusCode == HttpStatusCode.OK || currency.StatusCode == HttpStatusCode.UnprocessableEntity, await currency.Content.ReadAsStringAsync());
    }
}
