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
/// Runs against the real Maxio sandbox through the app (credentials come from the Maxio: configuration,
/// i.e. user-secrets). Nothing about Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient NewShopper() =>
        ClientFor(ApiTokenHelper.CreateToken($"shopper-{Guid.NewGuid():N}@example.com", new string[] { }));

    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<string> NewPlanHandleAsync()
    {
        var name = $"Test {Guid.NewGuid():N}";
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.5m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRoutesRefuseAShopper()
    {
        var response = await NewShopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRefusesAnUnknownBrandAndABadPrice()
    {
        var unknownBrand = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1m, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownBrand.StatusCode);
        Assert.IsTrue((await Json(unknownBrand)).TryGetProperty("reason", out _));

        var badPrice = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1.234m, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, badPrice.StatusCode);
    }

    [TestMethod]
    public async Task ANewPlanIsListedAndCanBeSubscribedToOnce()
    {
        var handle = await NewPlanHandleAsync();
        var shopper = NewShopper();

        var plans = await shopper.GetAsync("api/plans");
        plans.EnsureSuccessStatusCode();
        StringAssert.Contains(await plans.Content.ReadAsStringAsync(), handle);

        var first = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());

        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);

        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionHasALifecycleAndIsPrivateToItsOwner()
    {
        var planA = await NewPlanHandleAsync();
        var planB = await NewPlanHandleAsync();
        var shopper = NewShopper();

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var id = (await Json(created)).GetProperty("id").GetInt32();

        var page = await shopper.GetAsync($"api/subscriptions/{id}");
        page.EnsureSuccessStatusCode();
        Assert.IsTrue((await Json(page)).TryGetProperty("paid", out var paid) && paid.ValueKind is JsonValueKind.True or JsonValueKind.False);

        // someone else's subscription answers exactly like a missing one
        Assert.AreEqual(HttpStatusCode.NotFound, (await NewShopper().GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await NewShopper().PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        var cancelled = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancelled)).GetProperty("state").GetString());

        // switching a cancelled subscription puts the shopper on the new plan
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var body = await Json(switched);
        Assert.AreEqual("active", body.GetProperty("state").GetString());
        Assert.AreEqual(planB, body.GetProperty("plan").GetProperty("handle").GetString());

        var badDate = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-02-31");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task StaffMoveTheNextBillingDate()
    {
        var plan = await NewPlanHandleAsync();
        var shopper = NewShopper();
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });
        var id = (await Json(created)).GetProperty("id").GetInt32();

        var past = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, past.StatusCode);

        var date = DateTime.UtcNow.AddDays(45).ToString("yyyy-MM-dd");
        var moved = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        Assert.AreEqual(date, (await Json(moved)).GetProperty("nextBillingDate").GetString());
    }
}
