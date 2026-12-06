using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox (no stubs). They need the Maxio:* settings in
/// user-secrets or the Maxio__* environment variables; the app refuses to start without them.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.Timeout = TimeSpan.FromSeconds(120);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    [TestMethod]
    public async Task RoutesRequireAuthenticationAndRole()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brand = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedVerbatimAndAFailedConnectionIsAnswered502()
    {
        // Maxio:BaseUrl wins over the subdomain; nothing listens there, so the connection fails.
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.UseSetting("Maxio:BaseUrl", "http://127.0.0.1:1"));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task RefusesWithA4xxAndAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        var badBrand = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 1, brand = "No such brand" }),
            HttpStatusCode.UnprocessableEntity);
        Assert.IsFalse(string.IsNullOrWhiteSpace(badBrand.GetProperty("Message").GetString()));

        await Json(await shopper.GetAsync("api/subscriptions/1/usage?date=nonsense"), HttpStatusCode.BadRequest);
        await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" }), HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var otherShopper = Client(ApiTokenHelper.GetAdminUserToken()); // another user: must not see the shopper's subscription

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", price = 12.5, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", price = 20, brand = 2 }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual("Azure", planA.GetProperty("brand").GetProperty("name").GetString());

        // Repeating the same plan creation is answered with the plan that exists.
        var again = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", price = 12.5, brand = "Azure" }), HttpStatusCode.Created);
        Assert.AreEqual(planA.GetProperty("id").GetInt32(), again.GetProperty("id").GetInt32());

        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        StringAssert.Contains(plans.GetRawText(), handleA);

        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "an unpaid first charge means money is owed");

        // A shopper can hold several plans at once; the same plan twice is refused.
        var second = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, second.GetProperty("id").GetInt32());
        await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Conflict);

        await Json(await otherShopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.NotFound);

        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var pausedAgain = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", pausedAgain.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());

        // Switching a cancelled subscription puts the shopper on the new plan.
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("components").ValueKind);

        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        StringAssert.StartsWith(billed.GetProperty("nextBillingAt").GetString(), date);

        // Staff pricing in a currency the site does not have is refused with a reason.
        var refused = await admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("id").GetInt32()}/currency-prices", new { currency = "ZZZ", price = 5 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
    }
}
