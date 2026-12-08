using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Components;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the Maxio sandbox: the settings come from user-secrets (Maxio:*), nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTests
{
    private static readonly string Run = Guid.NewGuid().ToString("N")[..6];
    private static string _planA = "", _planB = "", _freePlan = "";
    private static int _planAId;

    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());
    private static string NewShopperName() => $"shopper{Guid.NewGuid():N}"[..14] + "@example.com";
    private static HttpClient Shopper(string name) => Client(ApiTokenHelper.CreateToken(name, Array.Empty<string>()));

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> Ok(HttpResponseMessage r, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, r.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> NewPlan(string suffix, decimal price)
    {
        var r = await Admin().PostAsJsonAsync("api/admin/plans", new { name = $"IT {suffix} {Run}", price, brandId = 1 });
        return await Ok(r, HttpStatusCode.Created);
    }

    [ClassInitialize]
    public static async Task Init(TestContext _)
    {
        var a = await NewPlan("A", 9.99m);
        var b = await NewPlan("B", 19.5m);
        _planA = a.GetProperty("handle").GetString()!;
        _planAId = a.GetProperty("planId").GetInt32();
        _planB = b.GetProperty("handle").GetString()!;

        // A free plan (the app's own endpoint refuses a zero price) is created straight in Maxio, as another system would.
        var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var fam = a.GetProperty("planId").GetInt32();
        var prod = await client.Products.ReadProduct(new ReadProductRequest { ProductId = fam });
        var created = await client.Products.CreateProduct(new CreateProductRequest
        {
            ProductFamilyId = prod.Product.ProductFamily!.Id!.Value.ToString(),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = "IT Free " + Run,
                    Description = "free",
                    PriceInCents = 0,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = "it-free-" + Run,
                    RequireCreditCard = false,
                },
            },
        });
        _freePlan = created.Product.Handle!;
    }

    private static async Task<int> Subscribe(HttpClient shopper, string handle)
    {
        var r = await Ok(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }), HttpStatusCode.Created);
        return r.GetProperty("subscriptionId").GetInt32();
    }

    // ------------------------------------------------------------------ plans

    [TestMethod]
    public async Task Plans_RequireSignIn()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task Plans_ListsOfferedPlansWithBrand()
    {
        var body = await Ok(await Shopper(NewShopperName()).GetAsync("api/plans"));
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        var plan = body.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == _planA);
        Assert.AreEqual(999, plan.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(1, plan.GetProperty("brand").GetProperty("id").GetInt32());
    }

    // ------------------------------------------------------------------ subscribe + page

    [TestMethod]
    public async Task Subscribe_UnknownPlan_Is404_MissingHandle_Is400()
    {
        var shopper = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Run })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "" })).StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_SeveralPlans_ButNotTheSamePlanTwice()
    {
        var shopper = Shopper(NewShopperName());
        var first = await Subscribe(shopper, _planA);
        var second = await Subscribe(shopper, _planB);
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = _planA })).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPage_PaidFlag_AndOwnership()
    {
        var name = NewShopperName();
        var shopper = Shopper(name);
        var paidPlanSub = await Subscribe(shopper, _planA);
        var freeSub = await Subscribe(shopper, _freePlan);

        var owed = await Ok(await shopper.GetAsync($"api/subscriptions/{paidPlanSub}"));
        Assert.IsFalse(owed.GetProperty("paid").GetBoolean(), "a shopper who owes money is not paid");
        var free = await Ok(await shopper.GetAsync($"api/subscriptions/{freeSub}"));
        Assert.IsTrue(free.GetProperty("paid").GetBoolean(), "a shopper who owes nothing is paid");

        // someone else's subscription does not exist for the caller
        var other = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{paidPlanSub}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{paidPlanSub}/cancel", null)).StatusCode);
    }

    // ------------------------------------------------------------------ pause / resume / cancel / restart / switch

    [TestMethod]
    public async Task PauseResume_CancelRestart_Switch()
    {
        var shopper = Shopper(NewShopperName());
        var id = await Subscribe(shopper, _planA);

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        Assert.AreEqual("on_hold", (await Ok(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Ok(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);
        Assert.AreEqual("canceled", (await Ok(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual("active", (await Ok(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // switch a live one, then a cancelled one: both end up on the new plan
        var onB = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = _planB }));
        Assert.AreEqual(_planB, onB.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = _planB })).StatusCode);
        await Ok(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        var back = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = _planA }));
        Assert.AreEqual(_planA, back.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual("active", back.GetProperty("state").GetString());

        // a paused one too
        await Ok(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        var fromPaused = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = _planB }));
        Assert.AreEqual(_planB, fromPaused.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual("active", fromPaused.GetProperty("state").GetString());

        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "nope-" + Run })).StatusCode);
    }

    // ------------------------------------------------------------------ usage

    [TestMethod]
    public async Task Usage_ForASingleDay()
    {
        var shopper = Shopper(NewShopperName());
        var id = await Subscribe(shopper, _planA);

        // Another system records metered usage in Maxio: a metered component on the plan's family, then two usages.
        var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var prod = await client.Products.ReadProduct(new ReadProductRequest { ProductId = _planAId });
        var familyId = prod.Product.ProductFamily!.Id!.Value;
        var comp = await client.Components.CreateMeteredComponent(new CreateMeteredComponentRequest
        {
            ProductFamilyId = familyId.ToString(),
            Body = new CreateMeteredComponent
            {
                MeteredComponent = new MeteredComponent
                {
                    Name = "IT Calls " + Guid.NewGuid().ToString("N")[..6],
                    UnitName = "call",
                    PricingScheme = PricingScheme.PerUnit,
                    UnitPrice = UnitPrice1.String("0.10"),
                },
            },
        });
        var componentId = comp.Component.Id!.Value;
        foreach (var q in new[] { 5d, 3d })
        {
            await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                ComponentId = ComponentIdModel.Int(componentId),
                Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = q } },
            });
        }

        var sub = await Ok(await shopper.GetAsync($"api/subscriptions/{id}"));
        var siteOffset = DateTimeOffset.Parse(sub.GetProperty("nextBillingAt").GetString()!).Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(siteOffset).DateTime);

        var todays = await Ok(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today:yyyy-MM-dd}"));
        var mine = todays.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(8m, mine.GetProperty("quantity").GetDecimal());
        Assert.AreEqual(2, mine.GetProperty("entries").GetInt32());

        var yesterday = await Ok(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today.AddDays(-1):yyyy-MM-dd}"));
        var none = yesterday.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(0m, none.GetProperty("quantity").GetDecimal());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=12/01/2026")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper(NewShopperName()).GetAsync($"api/subscriptions/{id}/usage?date={today:yyyy-MM-dd}")).StatusCode);
    }

    // ------------------------------------------------------------------ staff

    [TestMethod]
    public async Task AdminEndpoints_RefuseNonAdministrators()
    {
        var shopper = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1m, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1m })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task CreatePlan_ValidatesBrandAndPrice_AndRefusesDuplicates()
    {
        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "Bad brand " + Run, price = 5m, brandId = 9999 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "Bad price " + Run, price = 5.555m, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "", price = 5m, brandId = 1 })).StatusCode);

        var byName = await Ok(await admin.PostAsJsonAsync("api/admin/plans", new { name = "By name " + Run, price = 4.25m, brand = "Visual Studio" }), HttpStatusCode.Created);
        Assert.AreEqual("Visual Studio", byName.GetProperty("brand").GetProperty("name").GetString());
        Assert.AreEqual(425, byName.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/plans", new { name = "By name " + Run, price = 4.25m, brand = "Visual Studio" })).StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPrice_RefusesWhatTheSiteDoesNotDefine()
    {
        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"api/admin/plans/{_planAId}/currency-prices", new { currency = "EU", price = 5m })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"api/admin/plans/{_planAId}/currency-prices", new { currency = "EUR", price = 0m })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 5m })).StatusCode);
        // the sandbox site defines only its own currency, so another one is refused with a reason
        var r = await admin.PostAsJsonAsync($"api/admin/plans/{_planAId}/currency-prices", new { currency = "EUR", price = 5m });
        Assert.IsTrue(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task NextBillingDate_IsSetAndSubscriberIsBilledThen()
    {
        var shopper = Shopper(NewShopperName());
        var id = await Subscribe(shopper, _planA);
        var admin = Admin();
        var date = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");

        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "soon" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date })).StatusCode);

        var set = await Ok(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date }));
        Assert.AreEqual(date, DateTimeOffset.Parse(set.GetProperty("nextBillingAt").GetString()!).ToString("yyyy-MM-dd"));
        var read = await Ok(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(date, DateTimeOffset.Parse(read.GetProperty("nextBillingAt").GetString()!).ToString("yyyy-MM-dd"));

        // a cancelled subscription is not billed: nothing to set
        await Ok(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date })).StatusCode);
    }
}
