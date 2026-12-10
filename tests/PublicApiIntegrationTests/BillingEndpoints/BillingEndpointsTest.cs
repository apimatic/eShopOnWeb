using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>These tests talk to the Maxio sandbox (credentials come from the environment; nothing is stubbed).</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/plans");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsABrandFromTheCatalog()
    {
        var response = await As(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("/api/admin/plans", new { name = "No brand " + Guid.NewGuid().ToString("N"), monthlyPrice = 1, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanCannotBeSubscribedTo()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionOfSomebodyElseLooksMissing()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminSubscribeFlowRoundTrip()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Test plan " + suffix, monthlyPrice = 3.5, brandId = 1 });
        created.EnsureSuccessStatusCode();
        using var plan = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var handle = plan.RootElement.GetProperty("plan").GetProperty("handle").GetString();

        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var subscribed = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        subscribed.EnsureSuccessStatusCode();
        using var sub = JsonDocument.Parse(await subscribed.Content.ReadAsStringAsync());
        var id = sub.RootElement.GetProperty("subscription").GetProperty("id").GetInt32();

        var again = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        var paused = await shopper.PostAsync($"/api/subscriptions/{id}/pause", null);
        paused.EnsureSuccessStatusCode();
        var resumed = await shopper.PostAsync($"/api/subscriptions/{id}/resume", null);
        resumed.EnsureSuccessStatusCode();
        var cancelled = await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        cancelled.EnsureSuccessStatusCode();
        var restarted = await shopper.PostAsync($"/api/subscriptions/{id}/restart", null);
        restarted.EnsureSuccessStatusCode();

        var badDate = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=not-a-date");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);

        // clean up so the sandbox is left as found
        (await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)).EnsureSuccessStatusCode();
    }
}
