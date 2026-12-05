using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox (credentials come from the Maxio: user-secrets / configuration).
/// Nothing is stubbed. Each run creates its own plans and shopper so runs do not interfere.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly string Run = Guid.NewGuid().ToString("N")[..8];
    private static readonly string Shopper = $"shopper-{Run}@example.com";
    private static readonly string OtherShopper = $"other-{Run}@example.com";

    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Me => Client(ApiTokenHelper.GetUserToken(Shopper));
    private static HttpClient Other => Client(ApiTokenHelper.GetUserToken(OtherShopper));

    private static async Task<JsonElement> Json(HttpResponseMessage r, HttpStatusCode expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        Console.WriteLine($"{(int)r.StatusCode} {r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath}: {body}");
        Assert.AreEqual(expected, r.StatusCode, body);
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> NewPlan(string suffix, decimal price = 12.5m)
    {
        var r = await Admin.PostAsJsonAsync("api/admin/plans", new { name = $"Plan {suffix} {Run}", monthlyPrice = price, brand = "Azure" });
        return await Json(r, HttpStatusCode.Created);
    }

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var c = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var r1 = await Me.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r1.StatusCode);
        var r2 = await Me.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r2.StatusCode);
        var r3 = await Me.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r3.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var r = await Admin.PostAsJsonAsync("api/admin/plans", new { name = $"Nope {Run}", monthlyPrice = 5, brand = "Not A Brand" });
        await Json(r, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task SubscribeRejectsAPlanTheShopDoesNotOffer()
    {
        var r = await Me.PostAsJsonAsync("api/subscriptions", new { planHandle = $"no-such-plan-{Run}" });
        await Json(r, HttpStatusCode.NotFound);
        var r2 = await Me.PostAsJsonAsync("api/subscriptions", new { });
        await Json(r2, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task UsageIsReportedForTheDayRequestedOnly()
    {
        var plan = await NewPlan("U", 5m);
        var handle = plan.GetProperty("handle").GetString()!;
        var sub = await Json(await Me.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();

        var empty = await Json(await Me.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        var components = empty.GetProperty("components").EnumerateArray().ToList();
        if (components.Count == 0)
        {
            Assert.Inconclusive("The sandbox site attaches no metered component to a new subscription, so there is no usage to record.");
        }
        var componentId = components[0].GetProperty("componentId").GetInt32();

        // another system records usage in Maxio (here: straight through the SDK client the app uses)
        var maxio = (MaxioAdvancedBilling.MaxioAdvancedBillingClient)ProgramTest.Services.GetService(typeof(MaxioAdvancedBilling.MaxioAdvancedBillingClient))!;
        var recorded = await maxio.SubscriptionComponents.CreateUsage(new MaxioAdvancedBilling.Requests.SubscriptionComponents.CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = componentId,
            Body = new MaxioAdvancedBilling.Models.CreateUsageRequest
            {
                Usage = new MaxioAdvancedBilling.Models.CreateUsage { Quantity = 7, Memo = $"test {Run}" },
            },
        });
        var day = recorded.Usage.CreatedAt!.Value;                  // in the site's own offset, as Maxio reports it
        var dayText = day.ToString("yyyy-MM-dd");
        var other = day.AddDays(-1).ToString("yyyy-MM-dd");

        var hit = await Json(await Me.GetAsync($"api/subscriptions/{id}/usage?date={dayText}"), HttpStatusCode.OK);
        var comp = hit.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(7m, comp.GetProperty("totalQuantity").GetDecimal());

        var miss = await Json(await Me.GetAsync($"api/subscriptions/{id}/usage?date={other}"), HttpStatusCode.OK);
        var missComp = miss.GetProperty("components").EnumerateArray().First(c => c.GetProperty("componentId").GetInt32() == componentId);
        Assert.AreEqual(0m, missComp.GetProperty("totalQuantity").GetDecimal());

        await Json(await Other.GetAsync($"api/subscriptions/{id}/usage?date={dayText}"), HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task CurrencyPriceInASiteCurrency()
    {
        var maxio = (MaxioAdvancedBilling.MaxioAdvancedBillingClient)ProgramTest.Services.GetService(typeof(MaxioAdvancedBilling.MaxioAdvancedBillingClient))!;
        var site = await maxio.Sites.ReadSite();
        var currencies = site.Site?.NonPrimaryCurrencies ?? new System.Collections.Generic.List<string>();
        Console.WriteLine("site currencies: " + site.Site?.Currency + " + " + string.Join(",", currencies));
        var plan = await NewPlan("C", 8m);
        var planId = plan.GetProperty("id").GetInt32();

        // a currency the site does not define is refused with Maxio's reason
        var refused = await Admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "XTS", price = 9 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode, await refused.Content.ReadAsStringAsync());

        // unknown plan, bad input
        await Json(await Admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 9 }), HttpStatusCode.NotFound);
        await Json(await Admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = -1 }), HttpStatusCode.BadRequest);

        if (currencies.Count == 0) Assert.Inconclusive("The sandbox site defines no additional currency to price in.");
        var code = currencies[0];
        var ok = await Json(await Admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = code, price = 9 }), HttpStatusCode.Created);
        Assert.AreEqual(code, ok.GetProperty("currencyPrices").EnumerateArray().First().GetProperty("currency").GetString());
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var planA = await NewPlan("A", 10m);
        var planB = await NewPlan("B", 20m);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        // plans list contains both
        var plans = await Json(await Me.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // subscribe, no card
        var sub = await Json(await Me.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(handleA, sub.GetProperty("planHandle").GetString());

        // several subscriptions at once
        var sub2 = await Json(await Me.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        Assert.AreNotEqual(id, sub2.GetProperty("id").GetInt32());

        // page
        var page = await Json(await Me.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // not visible to someone else
        await Json(await Other.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.NotFound);
        await Json(await Other.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.NotFound);

        // pause / resume
        var paused = await Json(await Me.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Json(await Me.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
        Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());

        // switch while active
        var switched = await Json(await Me.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // cancel
        var canceled = await Json(await Me.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());

        // switch a cancelled subscription: ends up on the new plan
        var switchedCancelled = await Json(await Me.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
        Assert.AreEqual(handleA, switchedCancelled.GetProperty("planHandle").GetString());

        // restart a cancelled subscription
        var again = await Json(await Me.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
        var restarted = await Json(await Me.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());

        // restart of a subscription that is not cancelled: Maxio decides (it answers with the subscription, state unchanged)
        var notCancelled = await Me.PostAsync($"api/subscriptions/{id}/restart", null);
        Console.WriteLine($"restart on non-cancelled: {(int)notCancelled.StatusCode} {await notCancelled.Content.ReadAsStringAsync()}");
        Assert.IsTrue((int)notCancelled.StatusCode is 200 or (>= 400 and < 500));

        // usage
        var usage = await Json(await Me.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("components").ValueKind);
        await Json(await Me.GetAsync($"api/subscriptions/{id}/usage?date=yesterday"), HttpStatusCode.BadRequest);

        // next billing date (staff)
        var sub2Id = sub2.GetProperty("id").GetInt32();
        var date = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{sub2Id}/next-billing-date", new { date });
        var nbBody = await nb.Content.ReadAsStringAsync();
        Console.WriteLine($"next billing date: {(int)nb.StatusCode} {nbBody}");
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, nbBody);
        Assert.IsTrue(nbBody.Contains(date), nbBody);
        var past = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{sub2Id}/next-billing-date", new { date = "2001-01-01" });
        Assert.IsTrue((int)past.StatusCode is >= 400 and < 500, await past.Content.ReadAsStringAsync());
        await Json(await Admin.PutAsJsonAsync($"api/admin/subscriptions/{sub2Id}/next-billing-date", new { date = "soon" }), HttpStatusCode.BadRequest);

        // currency price
        var cp = await Admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("id").GetInt32()}/currency-prices", new { currency = "EUR", price = 9 });
        Console.WriteLine($"currency price: {(int)cp.StatusCode} {await cp.Content.ReadAsStringAsync()}");
    }
}
