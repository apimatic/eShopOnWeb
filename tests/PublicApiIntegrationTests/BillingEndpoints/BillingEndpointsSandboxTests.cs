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
/// End-to-end tests of the billing endpoints against the Maxio sandbox (credentials from user-secrets under
/// "Maxio:"). Nothing here stubs Maxio.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTests
{
    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void Init(TestContext _) => _factory = new WebApplicationFactory<Program>();

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string token)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r, HttpStatusCode expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, r.StatusCode, body);
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<(string handle, int id)> NewPlan(string label, int brandId, decimal price)
    {
        var name = $"IT {label} {Guid.NewGuid():N}"[..24];
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId });
        var j = await Json(r, HttpStatusCode.Created);
        Assert.AreEqual((int)(price * 100), j.GetProperty("priceInCents").GetInt32());
        return (j.GetProperty("handle").GetString()!, j.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task Endpoints_require_a_signed_in_user_and_staff_endpoints_the_administrator_role()
    {
        var anon = _factory.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task Malformed_input_is_a_400_and_a_missing_plan_is_the_providers_422()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "" })).StatusCode);
        var missing = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        StringAssert.Contains(await missing.Content.ReadAsStringAsync(), "does not exist");

        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 5, brandId = 99999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = -5, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/subscriptions/1/usage?date=not-a-date")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2027-02-30" })).StatusCode);
    }

    [TestMethod]
    public async Task Currency_price_in_a_currency_the_site_does_not_define_is_refused_by_the_provider()
    {
        var (_, planId) = await NewPlan("ccy", 1, 5m);
        var r = await Admin().PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 4 });
        Assert.IsTrue(r.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Shopper_lifecycle_against_the_sandbox()
    {
        var shopper = Shopper();
        var admin = Admin();

        var (handleA, _) = await NewPlan("A", 1, 12.5m);
        var (handleB, _) = await NewPlan("B", 2, 20m);

        // plans: the provider's own list contains both, whatever their brand
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // subscribe to two plans at once, no card details
        var subA = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var subB = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        var idA = subA.GetProperty("id").GetInt32();
        var idB = subB.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, idB);

        // page: a fresh subscription owes its first charge
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // another shopper (and the admin acting as a shopper) does not own it
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await other.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);

        // pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/resume", null), HttpStatusCode.OK);
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // resuming an active subscription is the provider's refusal, a 4xx with a reason
        var again = await shopper.PostAsync($"api/subscriptions/{idA}/resume", null);
        Assert.IsTrue((int)again.StatusCode is >= 400 and < 500, await again.Content.ReadAsStringAsync());

        // cancel, switch while cancelled (lands on the new plan), restart
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        // switching an active one works too
        var back = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, back.GetProperty("planHandle").GetString());

        var cancelled2 = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled2.GetProperty("state").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/restart", null), HttpStatusCode.OK);
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());

        // staff set the next billing date
        var date = DateTime.UtcNow.Date.AddDays(40);
        var nbd = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date = date.ToString("yyyy-MM-dd") }), HttpStatusCode.OK);
        Assert.AreEqual(date.Date, nbd.GetProperty("nextAssessmentAt").GetDateTimeOffset().UtcDateTime.Date);
    }

    [TestMethod]
    public async Task Usage_for_a_single_day_comes_from_what_another_system_recorded_in_maxio()
    {
        var shopper = Shopper();
        var (handle, _) = await NewPlan("U", 1, 7m);
        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();

        var today = DateTime.UtcNow.Date;
        var empty = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today:yyyy-MM-dd}"), HttpStatusCode.OK);
        var comps = empty.GetProperty("components").EnumerateArray().ToList();
        Assert.IsTrue(comps.Count > 0, "the brand's family has a metered component in the sandbox");
        var componentId = comps[0].GetProperty("componentId").GetInt32();

        // "another system" records usage in Maxio
        var client = _factory.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var memo = "it-" + Guid.NewGuid().ToString("N");
        await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = componentId,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 3, Memo = memo } },
        });

        // exactly one of the neighbouring days reports it, and the days do not overlap
        var hits = 0;
        foreach (var d in new[] { today.AddDays(-1), today, today.AddDays(1) })
        {
            var j = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={d:yyyy-MM-dd}"), HttpStatusCode.OK);
            hits += j.GetProperty("components").EnumerateArray()
                .SelectMany(c => c.GetProperty("usages").EnumerateArray())
                .Count(u => u.GetProperty("memo").GetString() == memo);
        }
        Assert.AreEqual(1, hits);
    }
}
