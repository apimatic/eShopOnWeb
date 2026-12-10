using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (settings from user-secrets); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string user, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(user, roles));
        return client;
    }

    private static HttpClient Admin() => As("admin@microsoft.com", "Administrators");

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Console.WriteLine($"{(int)response.StatusCode} {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} {body}");
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static StringContent NoBody() => new("", System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> NewPlan(HttpClient admin, decimal price = 12.50m)
    {
        var name = "Test plan " + Guid.NewGuid().ToString("N")[..8];
        return await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name, monthlyPrice = price, brandId = 1 }), HttpStatusCode.Created);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAMaxioApiKey()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "  " })));
        Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());
    }

    [TestMethod]
    public async Task EndpointsRequireTheRightRole()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/subscriptions", new { planHandle = "x" })).StatusCode);

        var shopper = As("demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task AdminValidatesNewPlans()
    {
        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Bad brand", monthlyPrice = 5, brandId = 99999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/plans", new { name = "", monthlyPrice = 5, brandId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycle()
    {
        var admin = Admin();
        var planA = await NewPlan(admin);
        var planB = await NewPlan(admin, 30m);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        var shopperName = $"shopper-{Guid.NewGuid():N}@example.com";
        var shopper = As(shopperName);

        // plans
        var plans = await Json(await shopper.GetAsync("/api/plans"), HttpStatusCode.OK);
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        // subscribe (no card), twice: the repeat answers with the same subscription
        var sub = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        var again = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        Assert.AreEqual(id, again.GetProperty("subscriptionId").GetInt32());
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        // a second plan at the same time
        var second = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, second.GetProperty("subscriptionId").GetInt32());

        // the page, with `paid`
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // someone else's subscription is not visible
        var other = As($"other-{Guid.NewGuid():N}@example.com");
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"/api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"/api/subscriptions/{id}/cancel", NoBody())).StatusCode);

        // usage: bad and good dates
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);
        var usage = await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.IsTrue(usage.GetProperty("components").EnumerateArray().All(c => c.GetProperty("quantity").GetDecimal() == 0));

        // pause / resume, each twice
        var paused = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", NoBody()), HttpStatusCode.OK);
        Console.WriteLine("paused state: " + paused.GetProperty("state"));
        await Json(await shopper.PostAsync($"/api/subscriptions/{id}/pause", NoBody()), HttpStatusCode.OK);
        var resumed = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", NoBody()), HttpStatusCode.OK);
        await Json(await shopper.PostAsync($"/api/subscriptions/{id}/resume", NoBody()), HttpStatusCode.OK);

        // switch while live
        var switched = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // cancel (twice), switch the cancelled one, restart (twice)
        var cancelled = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", NoBody()), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        await Json(await shopper.PostAsync($"/api/subscriptions/{id}/cancel", NoBody()), HttpStatusCode.OK);
        var switchedCancelled = await Json(await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, switchedCancelled.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", NoBody()), HttpStatusCode.OK);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());
        await Json(await shopper.PostAsync($"/api/subscriptions/{id}/restart", NoBody()), HttpStatusCode.OK);

        // staff: next billing date
        var date = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var billing = await Json(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        Assert.AreEqual(date, billing.GetProperty("nextBillingDate").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffPriceAPlanInAnotherCurrency()
    {
        var admin = Admin();
        var plan = await NewPlan(admin, 20m);
        var planId = plan.GetProperty("planId").GetInt32();
        // The sandbox site decides which currencies exist; a currency it has not enabled is refused with a reason.
        var refused = await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 18.5m });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "XTS");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "EURO", price = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task ShopperSeesMeteredUsageOnASingleDay()
    {
        var admin = Admin();
        var plan = await NewPlan(admin, 5m);
        var shopper = As($"shopper-{Guid.NewGuid():N}@example.com");
        var sub = await Json(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = plan.GetProperty("handle").GetString() }), HttpStatusCode.Created);
        var id = sub.GetProperty("subscriptionId").GetInt32();

        // Another system records usage in Maxio; here the test plays that system through the SDK.
        var maxio = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var first = await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2020-01-01"), HttpStatusCode.OK);
        var component = first.GetProperty("components").EnumerateArray().First();
        var componentId = component.GetProperty("componentId").GetInt32();
        UsageResponse? recorded = null;
        foreach (var quantity in new[] { 7d, 5d })
        {
            recorded = await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = id,
                ComponentId = componentId,
                Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = quantity, Memo = "integration test" } },
            });
        }

        var day = recorded!.Usage.CreatedAt!.Value; // the site's own calendar day
        var date = day.ToString("yyyy-MM-dd");
        var today = await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={date}"), HttpStatusCode.OK);
        Assert.AreEqual(12m, today.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId).GetProperty("quantity").GetDecimal());

        foreach (var other in new[] { day.AddDays(-1), day.AddDays(1) })
        {
            var json = await Json(await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={other:yyyy-MM-dd}"), HttpStatusCode.OK);
            Assert.AreEqual(0m, json.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId).GetProperty("quantity").GetDecimal());
        }
    }
}
