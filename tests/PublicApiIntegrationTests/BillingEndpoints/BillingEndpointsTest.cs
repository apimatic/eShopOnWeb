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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the Maxio sandbox named by the Maxio: settings (user-secrets). Nothing is stubbed.
/// Every plan these tests create carries a unique run suffix.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly string RunId = Guid.NewGuid().ToString("N")[..8];

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<string> CreatePlanAsync(string brand, string label, decimal price)
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = $"{label} {RunId}", monthlyPrice = price, brand });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("plan").GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "USD", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustBelongToACatalogBrand()
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = $"Nobrand {RunId}", monthlyPrice = 5, brand = "Not A Catalog Brand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRefusesAnUnknownPlan()
    {
        var response = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + RunId });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var handleA = await CreatePlanAsync(".NET", "Lifecycle A", 12.5m);
        var handleB = await CreatePlanAsync("Azure", "Lifecycle B", 30m);

        // the new plan is on offer, in its brand
        var plans = await Json(await Shopper.GetAsync("api/plans"));
        var offered = plans.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == handleA);
        Assert.AreEqual(".NET", offered.GetProperty("brand").GetString());
        Assert.AreEqual(1250, offered.GetProperty("priceInCents").GetInt64());

        // subscribe without card details; a second request for the same plan is refused
        var created = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = (await Json(created)).GetProperty("subscription");
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a first invoice is outstanding");
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);

        // several plans at once
        var second = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());

        // only the owner can see it
        Assert.AreEqual(HttpStatusCode.OK, (await Shopper.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        static string State(JsonElement e) => e.GetProperty("subscription").GetProperty("state").GetString()!;

        // pause / resume
        Assert.AreEqual("on_hold", State(await Json(await Shopper.PostAsync($"api/subscriptions/{id}/pause", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", State(await Json(await Shopper.PostAsync($"api/subscriptions/{id}/resume", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);

        // switch while active
        var switched = await Json(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB })).StatusCode);

        // cancel, switch the cancelled one back, restart
        Assert.AreEqual("canceled", State(await Json(await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        var switchedBack = await Json(await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }));
        Assert.AreEqual(handleA, switchedBack.GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "nope-" + RunId })).StatusCode);
        Assert.AreEqual("active", State(await Json(await Shopper.PostAsync($"api/subscriptions/{id}/restart", null))));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        // staff set the next billing date
        var date = DateTime.UtcNow.Date.AddDays(40);
        var set = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = date.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        var next = (await Json(set)).GetProperty("subscription").GetProperty("nextBillingAt").GetDateTimeOffset();
        Assert.AreEqual(date.Date, next.Date);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2031-02-30" })).StatusCode);
    }

    [TestMethod]
    public async Task UsageForADayIsFilteredToThatDay()
    {
        var handle = await CreatePlanAsync(".NET", "Usage", 5m);
        var created = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("subscription").GetProperty("id").GetInt32();

        // "another system" records metered usage in Maxio
        var maxio = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var components = await maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id });
        var metered = components.Select(c => c.Component).FirstOrDefault(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null);
        if (metered is null) Assert.Inconclusive("The sandbox site has no metered component attached to new subscriptions.");
        var componentId = metered.ComponentId!.Value;
        var memo = "usage-" + RunId;
        await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
            ComponentId = ComponentIdModel.Int(componentId),
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = memo } },
        });

        // the day the usage was recorded, in the site's own time zone
        var recorded = (await maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
        {
            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
            ComponentId = ComponentIdModel.Int(componentId),
        })).Select(u => u.Usage).First(u => u!.Memo == memo)!.CreatedAt!.Value;
        var day = DateOnly.FromDateTime(recorded.DateTime);

        async Task<decimal> TotalFor(DateOnly d)
        {
            var response = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={d:yyyy-MM-dd}");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var component = (await Json(response)).GetProperty("components").EnumerateArray()
                .First(c => c.GetProperty("componentId").GetInt32() == componentId);
            return component.GetProperty("usages").EnumerateArray()
                .Where(u => u.GetProperty("memo").GetString() == memo)
                .Sum(u => u.GetProperty("quantity").GetDecimal());
        }

        Assert.AreEqual(7m, await TotalFor(day));
        Assert.AreEqual(0m, await TotalFor(day.AddDays(-1)));
        Assert.AreEqual(0m, await TotalFor(day.AddDays(1)));

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=2026-13-40")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}/usage?date={day:yyyy-MM-dd}")).StatusCode);
    }

    [TestMethod]
    public async Task TwoSimultaneousSubscribesCreateOneSubscription()
    {
        var handle = await CreatePlanAsync("Visual Studio", "Race", 4m);
        var results = await Task.WhenAll(
            Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }),
            Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }));

        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [TestMethod]
    public async Task TwoSimultaneousPlanCreationsCreateOnePlan()
    {
        var name = $"Race plan {RunId}";
        var results = await Task.WhenAll(
            Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 3, brand = "SQL Server" }),
            Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 3, brand = "SQL Server" }));

        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, results.Count(r => (int)r.StatusCode is 409 or 422));
    }

    [TestMethod]
    public async Task CurrencyPriceRefusesWhatTheSiteCannotTake()
    {
        var handle = await CreatePlanAsync("SQL Server", "Currency", 9m);
        var plans = await Json(await Shopper.GetAsync("api/plans"));
        var planId = plans.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == handle).GetProperty("id").GetInt32();

        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "USD", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EURO", price = 1 })).StatusCode);
        // a currency the site has not enabled
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 10 })).StatusCode);
    }
}
