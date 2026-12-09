using System.Linq;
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
/// End-to-end tests of the billing endpoints. They call the real Maxio sandbox (credentials come from
/// the Maxio: configuration section / user-secrets) — Maxio is never stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    public TestContext TestContext { get; set; } = null!;

    private static HttpClient Client(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token != null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<JsonElement> Expect(HttpResponseMessage r, HttpStatusCode status)
    {
        var text = await r.Content.ReadAsStringAsync();
        TestContext.WriteLine($"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath} -> {(int)r.StatusCode} {(text.Length > 400 ? text.Substring(0, 400) : text)}");
        Assert.AreEqual(status, r.StatusCode, text);
        return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task EndpointsRequireSignIn_AndStaffEndpointsRequireTheAdministratorRole()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("api/subscriptions/1")).StatusCode);

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task StaffInputIsValidated_WithA4xxAndAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var j = await Expect(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Bad", monthlyPrice = 5, brand = "No Such Brand" }), HttpStatusCode.UnprocessableEntity);
        StringAssert.Contains(j.GetProperty("Message").GetString(), "brand");
        await Expect(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Bad", monthlyPrice = 0, brand = "Azure" }), HttpStatusCode.UnprocessableEntity);
        await Expect(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Bad", monthlyPrice = 1.234, brand = "Azure" }), HttpStatusCode.UnprocessableEntity);
        await Expect(await admin.PostAsJsonAsync("api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 5 }), HttpStatusCode.NotFound);
        await Expect(await admin.PutAsJsonAsync("api/admin/subscriptions/999999999/next-billing-date", new { date = "2030-01-01" }), HttpStatusCode.NotFound);
        await Expect(await admin.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "not-a-date" }), HttpStatusCode.UnprocessableEntity);
    }

    [TestMethod]
    public async Task ShopperJourney_AgainstTheSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);

        // F8: staff add two plans
        var planA = await Expect(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan A {suffix}", monthlyPrice = 12.5, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Expect(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan B {suffix}", monthlyPrice = 20, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(12.5m, planA.GetProperty("monthlyPrice").GetDecimal());
        await Expect(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test Plan A {suffix}", monthlyPrice = 12.5, brand = "Azure" }), HttpStatusCode.Conflict);

        // F1: the shopper lists plans
        var plans = await Expect(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.Contains(handles, handleA);
        CollectionAssert.Contains(handles, handleB);

        // F2: subscribe (no card), a handle that is not offered is refused
        await Expect(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix }), HttpStatusCode.UnprocessableEntity);
        var subA = await Expect(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var idA = subA.GetProperty("id").GetInt32();
        await Expect(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Conflict);
        // several plans at once
        var subB = await Expect(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        var idB = subB.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, idB);

        // F3: subscription page with paid; somebody else's subscription is not found
        var page = await Expect(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
        Assert.IsTrue(page.TryGetProperty("paid", out var paid) && (paid.ValueKind == JsonValueKind.True || paid.ValueKind == JsonValueKind.False));
        await Expect(await admin.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.NotFound);
        await Expect(await admin.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.NotFound);

        // F4: pause / resume
        var paused = await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.Conflict);
        var resumed = await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // F7: usage for a day
        var usage = await Expect(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.IsTrue(usage.TryGetProperty("components", out _));
        await Expect(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=garbage"), HttpStatusCode.UnprocessableEntity);

        // F10: staff set the next billing date
        var date = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        await Expect(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date }), HttpStatusCode.OK);
        var afterDate = await Expect(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
        StringAssert.StartsWith(afterDate.GetProperty("currentPeriodEndsAt").GetString(), date);
        await Expect(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date = "2001-01-01" }), HttpStatusCode.UnprocessableEntity);

        // F6: switch an active subscription
        var switched = await Expect(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        await Expect(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.Conflict);

        // F5: cancel, then switch the cancelled one (must end up active on the new plan), cancel and restart
        var cancelled = await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.Conflict);
        var back = await Expect(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, back.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", back.GetProperty("state").GetString());
        await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK);
        var restarted = await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        await Expect(await shopper.PostAsync($"api/subscriptions/{idA}/restart", null), HttpStatusCode.Conflict);

        // F9: price in another currency (the sandbox site decides which currencies are enabled)
        var planId = planA.GetProperty("id").GetInt32();
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 11.25 });
        var curText = await cur.Content.ReadAsStringAsync();
        TestContext.WriteLine($"currency price -> {(int)cur.StatusCode} {curText}");
        Assert.IsTrue(cur.StatusCode == HttpStatusCode.OK || cur.StatusCode == HttpStatusCode.UnprocessableEntity, curText);
    }
}
