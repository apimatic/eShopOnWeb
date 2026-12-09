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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs against the Maxio sandbox named by the Maxio: settings; nothing is stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper(string name = "demouser@microsoft.com") => Client(ApiTokenHelper.CreateTokenFor(name, []));
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> NewPlan(string brand = "Azure")
    {
        var name = "T" + Guid.NewGuid().ToString("N")[..10];
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 3.25m, brand });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansNeedASignedInUser()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var r = await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await Shopper().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanWithUnknownBrandIsRefused()
    {
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task UnknownPlanCannotBeSubscribed()
    {
        var r = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperLifecycleAndOwnership()
    {
        var handleA = await NewPlan();
        var handleB = await NewPlan();
        var user = $"it-{Guid.NewGuid():N}"[..14] + "@microsoft.com";
        var shopper = Shopper(user);

        var plans = await Json(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("subscriptionId").GetInt32();

        // a second, different plan at the same time
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreNotEqual(id, (await Json(second)).GetProperty("subscriptionId").GetInt32());

        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(JsonValueKind.False, page.GetProperty("paid").ValueKind); // an invoice is open

        // someone else's subscription looks like a missing one
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper("other@microsoft.com").GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper("other@microsoft.com").PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switched)).GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        // metered usage recorded by "another system" (the Maxio client directly)
        var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var comps = await client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id });
        var metered = comps.Select(c => c.Component).FirstOrDefault(c => c?.Kind == MaxioAdvancedBilling.Models.Enums.ComponentKind.MeteredComponent);
        if (metered?.ComponentId is int componentId)
        {
            var usage = await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = id,
                ComponentId = componentId,
                Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 5 } }
            });
            var day = usage.Usage.CreatedAt!.Value.Date;
            var u = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={day:yyyy-MM-dd}"));
            var total = u.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("quantity").GetDecimal());
            Assert.IsTrue(total >= 5, u.ToString());
            var other = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={day.AddDays(-3):yyyy-MM-dd}"));
            Assert.AreEqual(0m, other.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("quantity").GetDecimal()));
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=10-12-2026")).StatusCode);
    }

    [TestMethod]
    public async Task StaffSetsNextBillingDate()
    {
        var handle = await NewPlan();
        var shopper = Shopper($"nb-{Guid.NewGuid():N}"[..12] + "@microsoft.com");
        var id = (await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }))).GetProperty("subscriptionId").GetInt32();
        var date = DateTime.UtcNow.Date.AddDays(40);
        var r = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = date.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var next = (await Json(r)).GetProperty("nextBillingDate").GetDateTimeOffset();
        Assert.AreEqual(date, next.UtcDateTime.Date);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }
}
