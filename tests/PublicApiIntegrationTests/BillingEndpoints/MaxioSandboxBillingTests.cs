using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox (nothing is stubbed). They need Maxio:ApiKey, Maxio:Subdomain
/// and Maxio:Environment in the PublicApi user-secrets (or the environment), like the app itself.
/// </summary>
[TestClass]
public class MaxioSandboxBillingTests
{
    private static readonly string Shopper = $"billing.test.{Guid.NewGuid():N}@example.com";
    private static readonly string OtherShopper = $"billing.other.{Guid.NewGuid():N}@example.com";

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient AdminClient() => ClientFor(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient ShopperClient(string name) => ClientFor(ApiTokenHelper.GetTokenFor(name));

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string> NewPlan(string name, decimal price, int brandId = 2)
    {
        var created = await Json(await AdminClient().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId }), HttpStatusCode.Created);
        return created.GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireSignIn_AndStaffEndpointsRequireTheAdministratorRole()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/plans")).StatusCode);
        var forbidden = await ShopperClient(Shopper).PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [TestMethod]
    public async Task CreatePlan_RefusesABrandOutsideTheCatalog()
    {
        var response = await AdminClient().PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" });
        var body = await Json(response, HttpStatusCode.BadRequest);
        StringAssert.Contains(body.GetProperty("message").GetString(), "brand");
    }

    [TestMethod]
    public async Task SubscriptionLifecycle_RunsAgainstTheSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var planA = await NewPlan($"Test A {suffix}", 7.5m);
        var planB = await NewPlan($"Test B {suffix}", 15m, 1);

        // the new plans are offered to shoppers
        var shopper = ShopperClient(Shopper);
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        StringAssert.Contains(plans.ToString(), planA);

        // unknown plan -> 404 with a reason
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "an unpaid signup invoice means the shopper still owes money");

        // the same plan twice is refused; the shopper can hold another plan as well
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA })).StatusCode);
        var second = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, second.GetProperty("id").GetInt32());

        // someone else's subscription does not exist for another shopper
        Assert.AreEqual(HttpStatusCode.NotFound, (await ShopperClient(OtherShopper).GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // cancel / restart
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // switch while active, then again after cancelling: always ends on the new plan
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB }), HttpStatusCode.OK);
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());
        await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        var switchedCanceled = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planA }), HttpStatusCode.OK);
        Assert.AreEqual(planA, switchedCanceled.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switchedCanceled.GetProperty("state").GetString());

        // next billing date (staff only)
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var billed = await Json(await AdminClient().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date }), HttpStatusCode.OK);
        StringAssert.StartsWith(billed.GetProperty("currentPeriodEndsAt").GetString(), date);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await AdminClient().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date })).StatusCode);

        // usage recorded by another system shows up on the day it was recorded, and not on other days
        var maxio = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var components = await maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id });
        var metered = System.Linq.Enumerable.FirstOrDefault(components, c => c.Component?.Kind == MaxioAdvancedBilling.Models.Enums.ComponentKind.MeteredComponent && c.Component.ArchivedAt == null)?.Component;
        if (metered?.ComponentId is int componentId)
        {
            await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                ComponentId = ComponentIdModel.Int(componentId),
                Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = "sandbox test" } }
            });
            var today = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
            Assert.IsTrue(today.ToString().Contains("sandbox test"), today.ToString());
            var other = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2001-01-01"), HttpStatusCode.OK);
            Assert.IsFalse(other.ToString().Contains("sandbox test"), other.ToString());
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // clean up what the test created in the sandbox
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        await shopper.PostAsync($"api/subscriptions/{second.GetProperty("id").GetInt32()}/cancel", null);
    }
}
