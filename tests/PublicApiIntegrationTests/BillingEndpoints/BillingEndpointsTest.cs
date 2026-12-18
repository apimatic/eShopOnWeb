using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Components;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs the billing endpoints against the real Maxio sandbox (credentials come from the Maxio: configuration,
/// i.e. user-secrets). Nothing is stubbed. Each run creates uniquely named plans in the sandbox site.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static HttpClient _shopper = null!;
    private static HttpClient _admin = null!;
    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];

    private static async Task<HttpClient> Client(string user)
    {
        var anon = _factory.CreateClient();
        var login = await anon.PostAsJsonAsync("api/authenticate", new { username = user, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [ClassInitialize]
    public static async Task Init(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>();
        _shopper = await Client("demouser@microsoft.com");
        _admin = await Client("admin@microsoft.com");
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<JsonElement> NewPlan(string name, decimal price)
    {
        var r = await _admin.PostAsJsonAsync("api/admin/plans", new { name = $"{name} {Suffix}", monthlyPrice = price, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return await Json(r);
    }

    [TestMethod]
    public async Task Endpoints_Require_Sign_In_And_Role()
    {
        var anon = _factory.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        var asShopper = await _shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, asShopper.StatusCode);
    }

    [TestMethod]
    public async Task Staff_Plan_Rules()
    {
        var bad = await _admin.PostAsJsonAsync("api/admin/plans", new { name = "Ghost", monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        var free = await _admin.PostAsJsonAsync("api/admin/plans", new { name = "Ghost", monthlyPrice = -1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.BadRequest, free.StatusCode);

        var plan = await NewPlan("Rules", 7.25m);
        Assert.AreEqual("Azure", plan.GetProperty("brand").GetString());
        Assert.AreEqual(7.25m, plan.GetProperty("monthlyPrice").GetDecimal());
        // the same request twice is one plan
        var again = await _admin.PostAsJsonAsync("api/admin/plans", new { name = $"Rules {Suffix}", monthlyPrice = 7.25m, brand = "Azure" });
        Assert.AreEqual(plan.GetProperty("id").GetInt32(), (await Json(again)).GetProperty("id").GetInt32());

        var plans = await Json(await _shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == plan.GetProperty("handle").GetString()));

        var ccy = await _admin.PostAsJsonAsync($"api/admin/plans/{plan.GetProperty("id").GetInt32()}/currency-prices", new { currency = "ZZZ", price = 5 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ccy.StatusCode, "Maxio refuses a currency the site does not define");
        var missing = await _admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 5 });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [TestMethod]
    public async Task Subscription_Lifecycle_Usage_And_Billing_Date()
    {
        var gold = await NewPlan("Lifecycle Gold", 12.50m);
        var silver = await NewPlan("Lifecycle Silver", 5m);
        var goldHandle = gold.GetProperty("handle").GetString()!;
        var silverHandle = silver.GetProperty("handle").GetString()!;

        // subscribe, twice at once: one subscription, every caller gets it
        var both = await Task.WhenAll(
            _shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = goldHandle }),
            _shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = goldHandle }));
        Assert.IsTrue(both.All(r => r.IsSuccessStatusCode));
        var ids = (await Task.WhenAll(both.Select(Json))).Select(j => j.GetProperty("id").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        var id = ids[0];

        var bogus = await _shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bogus.StatusCode);

        // several plans at once
        var second = await _shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = silverHandle });
        Assert.IsTrue(second.IsSuccessStatusCode);
        Assert.AreNotEqual(id, (await Json(second)).GetProperty("id").GetInt32());

        // the page, with paid = false while money is owed
        var page = await Json(await _shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(goldHandle, page.GetProperty("planHandle").GetString());
        Assert.AreEqual(page.GetProperty("balanceDue").GetDecimal() <= 0, page.GetProperty("paid").GetBoolean());

        // someone else's subscription looks like no subscription
        Assert.AreEqual(HttpStatusCode.NotFound, (await _admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume (repeats are fine)
        Assert.AreEqual("on_hold", (await Json(await _shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("on_hold", (await Json(await _shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await _shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // cancel, switch while cancelled, restart
        Assert.AreEqual("canceled", (await Json(await _shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var switched = await _shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = silverHandle });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(silverHandle, (await Json(switched)).GetProperty("planHandle").GetString());
        var badSwitch = await _shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.BadRequest, badSwitch.StatusCode);
        var restarted = await Json(await _shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreEqual("active", restarted.GetProperty("state").GetString());
        Assert.AreEqual(silverHandle, restarted.GetProperty("planHandle").GetString());

        // next billing date (staff only)
        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _shopper.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date })).StatusCode);
        var nbd = await _admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());
        Assert.IsTrue((await Json(nbd)).GetProperty("nextBillingDate").GetString()!.StartsWith(date));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "soon" })).StatusCode);

        // usage on a day: a metered component, usage recorded in Maxio by "another system" (the SDK here)
        var client = _factory.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var families = await client.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest());
        var familyId = families.Select(f => f.ProductFamily).First(f => f!.Handle == "eshop-brand-1")!.Id!.Value;
        var comp = await client.Components.CreateMeteredComponent(new CreateMeteredComponentRequest
        {
            ProductFamilyId = familyId.ToString(),
            Body = new CreateMeteredComponent
            {
                MeteredComponent = new MeteredComponent
                {
                    Name = $"Calls {Suffix}", UnitName = "call", PricingScheme = PricingScheme.PerUnit, UnitPrice = "1.0"
                }
            }
        });
        var componentId = comp.Component.Id!.Value;
        await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
            ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = "integration test" } }
        });
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var usage = await _shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        var u = await Json(usage);
        var row = u.GetProperty("components").EnumerateArray().FirstOrDefault(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(7m, row.GetProperty("totalQuantity").GetDecimal(), u.ToString());
        var quiet = await Json(await _shopper.GetAsync($"api/subscriptions/{id}/usage?date=2020-01-01"));
        Assert.IsTrue(quiet.GetProperty("components").EnumerateArray().All(c => c.GetProperty("totalQuantity").GetDecimal() == 0));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _shopper.GetAsync($"api/subscriptions/{id}/usage?date=01-01-2020")).StatusCode);
    }
}
