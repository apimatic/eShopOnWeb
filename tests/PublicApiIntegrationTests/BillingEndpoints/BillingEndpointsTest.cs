using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox site named by the Maxio: settings (user-secrets). Nothing is stubbed.
/// Every plan is created under a unique name; tests are skipped (inconclusive) when the settings are absent.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static string? _skip;
    private static string _planHandle = "";
    private static string _otherPlanHandle = "";

    private static HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    [ClassInitialize]
    public static async Task Init(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>();
        try
        {
            using var scope = _factory.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<MaxioSettings>();
            settings.Validate();
        }
        catch (Exception ex)
        {
            _skip = "Maxio settings are not configured (user-secrets Maxio:*): " + ex.Message;
            return;
        }

        // Test traffic must only ever reach a Maxio test site.
        using (var scope = _factory.Services.CreateScope())
        {
            var maxio = scope.ServiceProvider.GetRequiredService<MaxioAdvancedBilling.MaxioAdvancedBillingClient>();
            var site = (await maxio.Sites.ReadSite()).Site;
            if (site?.Test != true) { _skip = "The configured Maxio site is not a test site."; return; }
        }

        _planHandle = await CreatePlan(9.99m);
        _otherPlanHandle = await CreatePlan(4.50m);
    }

    private static async Task<string> CreatePlan(decimal price)
    {
        var response = await Admin.PostAsJsonAsync("/api/admin/plans", new { name = "IT " + Guid.NewGuid().ToString("N")[..8], monthlyPrice = price, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString()!;
    }

    [TestInitialize]
    public void SkipIfUnconfigured()
    {
        if (_skip != null) Assert.Inconclusive(_skip);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    [TestMethod]
    public async Task ShopperRoutesNeedAToken_AdminRoutesNeedTheAdministratorRole()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/plans")).StatusCode);
        var denied = await Shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [TestMethod]
    public async Task PlanBrandMustBeInTheCatalog()
    {
        var response = await Admin.PostAsJsonAsync("/api/admin/plans", new { name = "Nope", monthlyPrice = 1, brand = "NotABrand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var plans = await Json(await Shopper.GetAsync("/api/plans"));
        StringAssert.Contains(plans.GetRawText(), _planHandle);

        var unknown = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "not-a-listed-plan" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);

        var created = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = _planHandle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Json(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "the shopper owes the first month");

        // someone else's subscription looks like a missing one
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        Assert.AreEqual("on_hold", (await Json(await Shopper.PostAsync($"/api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await Shopper.PostAsync($"/api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"/api/subscriptions/{id}/resume", null)).StatusCode);

        Assert.AreEqual("canceled", (await Json(await Shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await Shopper.PostAsync($"/api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // switch a cancelled subscription: it ends up active on the new plan
        await Shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
        var switched = await Json(await Shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = _otherPlanHandle }));
        Assert.AreEqual("active", switched.GetProperty("state").GetString());
        Assert.AreEqual(_otherPlanHandle, switched.GetProperty("planHandle").GetString());

        var usage = await Shopper.GetAsync($"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2026-02-30")).StatusCode);

        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date })).StatusCode);
        var moved = await Admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await Json(moved)).GetProperty("currentPeriodEndsAt").GetString(), date);

        Assert.AreEqual("canceled", (await Json(await Shopper.PostAsync($"/api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task CurrencyPriceMustBeInACurrencyTheSiteHas()
    {
        var plans = await Json(await Shopper.GetAsync("/api/plans"));
        var planId = plans.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == _planHandle).GetProperty("id").GetInt32();
        var response = await Admin.PostAsJsonAsync($"/api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 5 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 5 })).StatusCode);
    }
}
