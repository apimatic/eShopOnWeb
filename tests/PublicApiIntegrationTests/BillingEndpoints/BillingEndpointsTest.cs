using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Billing endpoints against the real Maxio sandbox. The credentials come from the environment variables
/// MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN / MAXIO_ENVIRONMENT at run time (nothing is stored in the repository);
/// without them the sandbox tests are inconclusive.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static WebApplicationFactory<Program> Sandbox()
    {
        var key = Environment.GetEnvironmentVariable("MAXIO_API_KEY");
        var site = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
        var env = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(env))
            Assert.Inconclusive("The Maxio sandbox environment variables are not set.");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = key,
                ["Maxio:Subdomain"] = site,
                ["Maxio:Environment"] = env
            })));
    }

    private static HttpClient As(WebApplicationFactory<Program> app, string? token)
    {
        var client = app.CreateClient();
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task HostRefusesToStartWithoutApiKey()
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = " " })));
        await Assert.ThrowsExceptionAsync<Microsoft.Extensions.Options.OptionsValidationException>(async () =>
        {
            using var client = app.CreateClient();
            await client.GetAsync("/api/plans");
        });
    }

    [TestMethod]
    public async Task BillingEndpointsRequireAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task AdminEndpointsRefuseAShopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("/api/admin/plans", new { name = "x", price = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanCreationRejectsAnUnknownBrandWith400()
    {
        using var app = Sandbox();
        using var admin = As(app, ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "No brand", price = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAgainstSandbox()
    {
        using var app = Sandbox();
        using var admin = As(app, ApiTokenHelper.GetAdminUserToken());
        using var shopper = As(app, ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans under two catalog brands
        var a = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"IT A {tag}", price = 12.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode, await a.Content.ReadAsStringAsync());
        var b = await admin.PostAsJsonAsync("/api/admin/plans", new { name = $"IT B {tag}", price = 20, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, b.StatusCode, await b.Content.ReadAsStringAsync());
        var planA = (await a.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;
        var planB = (await b.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;

        // the shopper sees them
        var plans = await shopper.GetFromJsonAsync<JsonElement>("/api/plans");
        var handles = plans.EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { planA, planB }, handles);

        // a plan that is not offered is refused
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        // subscribe without card details, and a second subscription to the same plan is a conflict
        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = planA })).StatusCode);

        // subscription page, with paid; somebody else's subscription is a 404
        var page = await shopper.GetFromJsonAsync<JsonElement>($"/api/subscriptions/{id}");
        Assert.AreEqual(planA, page.GetProperty("planHandle").GetString());
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind);   // a paid plan, nothing paid yet
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // pause / resume (state preconditions answer 409)
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"/api/subscriptions/{id}/pause", null)));
        Assert.AreEqual("active", await State(shopper.PostAsync($"/api/subscriptions/{id}/resume", null)));

        // switch plan, then cancel, switch while cancelled, restart
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(planB, (await switched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)).StatusCode);
        var again = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(planA, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());
        Assert.AreEqual("active", await State(shopper.PostAsync($"/api/subscriptions/{id}/restart", null)));

        // usage for a day
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date={today}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // staff set the next billing date
        var next = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var set = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await set.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nextBillingAt").GetString(), next);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" })).StatusCode);

        // clean up so the sandbox keeps no live subscription of ours
        await shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("state").GetString();
    }
}
