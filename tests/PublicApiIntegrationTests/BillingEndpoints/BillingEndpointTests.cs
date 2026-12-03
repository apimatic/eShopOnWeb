using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the real Maxio sandbox (credentials come from the Maxio: configuration, i.e. user-secrets).
/// Every run uses its own plans and its own shopper, so runs do not collide.
/// </summary>
[TestClass]
public class BillingEndpointTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenToShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceIsRefusedWhenTheSiteHasNoSuchCurrency()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var id = Guid.NewGuid().ToString("N")[..8];
        var plan = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test C {id}", monthlyPrice = 4, brandId = 1 }), HttpStatusCode.Created);
        var response = await admin.PostAsJsonAsync($"api/admin/plans/{plan.GetProperty("id").GetInt32()}/currency-prices", new { currency = "XTS", price = 4 });
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetUserToken($"billing-{id}@example.com"));
        var other = Client(ApiTokenHelper.GetUserToken($"billing-other-{id}@example.com"));

        // staff add two plans
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {id}", monthlyPrice = 7.5, brandId = 1 }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {id}", monthlyPrice = 3, brandId = 1 }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(750, planA.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(1, planA.GetProperty("brandId").GetInt32());

        // the shopper sees them
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // an unknown plan is refused; two identical requests at once give one subscription
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }));
        var first = await Json(both[0], HttpStatusCode.OK);
        var second = await Json(both[1], HttpStatusCode.OK);
        var sub = first.GetProperty("id").GetInt32();
        Assert.AreEqual(sub, second.GetProperty("id").GetInt32());

        // the subscription page: money is owed on a paid plan billed by invoice
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{sub}"), HttpStatusCode.OK);
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // someone else's subscription is not found
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{sub}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{sub}/cancel", null)).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{sub}/pause", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{sub}/resume", null), HttpStatusCode.OK)).GetProperty("state").GetString());

        // cancel, switch while cancelled, restart
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{sub}/cancel", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{sub}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{sub}/restart", null), HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync($"api/subscriptions/{sub}/switch", new { planHandle = handleB })).StatusCode);

        // usage for a day: a valid date answers, a bad date is a 400
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{sub}/usage?date={today}"), HttpStatusCode.OK);
        Assert.AreEqual(today, usage.GetProperty("date").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{sub}/usage?date=12-03-2026")).StatusCode);

        // staff set the next billing date
        var target = DateTime.UtcNow.AddMonths(2).Date;
        var billing = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{sub}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") }), HttpStatusCode.OK);
        Assert.AreEqual(target.Date, billing.GetProperty("nextBillingAt").GetDateTimeOffset().Date);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"api/admin/subscriptions/{sub}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }
}
