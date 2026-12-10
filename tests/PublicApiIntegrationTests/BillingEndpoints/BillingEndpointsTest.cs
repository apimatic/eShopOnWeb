using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Live tests against the Maxio sandbox (credentials come from user-secrets / Maxio__* environment variables).
/// Nothing is stubbed: each test run creates its own plans and subscribes to them.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> CreatePlanAsync(decimal price = 5.25m, string brand = "Azure")
    {
        var name = "Test " + Guid.NewGuid().ToString("N")[..10];
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brand });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await Json(response);
    }

    [TestMethod]
    public async Task EndpointsRequireTheRightRole()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "n", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand()
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans",
            new { name = "Nope " + Guid.NewGuid().ToString("N")[..6], monthlyPrice = 3, brand = "Not A Brand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffPlanIsListedAndDuplicateIsRefused()
    {
        var plan = await CreatePlanAsync(7.5m);
        var handle = plan.GetProperty("handle").GetString()!;
        Assert.IsFalse(string.IsNullOrEmpty(handle));

        var list = await Json(await Shopper.GetAsync("api/plans"));
        var found = false;
        foreach (var p in list.GetProperty("plans").EnumerateArray())
        {
            if (p.GetProperty("handle").GetString() != handle) continue;
            found = true;
            Assert.AreEqual(7.5m, p.GetProperty("monthlyPrice").GetDecimal());
            Assert.AreEqual("Azure", p.GetProperty("brand").GetString());
        }
        Assert.IsTrue(found, "the new plan is offered to shoppers");

        var again = await Admin.PostAsJsonAsync("api/admin/plans",
            new { name = plan.GetProperty("name").GetString(), monthlyPrice = 7.5, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var planA = await CreatePlanAsync(5m);
        var planB = await CreatePlanAsync(9m, ".NET");
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;

        // subscribe, including a second plan at the same time, a duplicate and an unknown plan
        var created = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Json(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB })).StatusCode);

        // subscription page: the first charge is owed, so paid is false
        var page = await Json(await Shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // a subscription of another user is not visible
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", (await Json(await Shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await Shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // usage on a day: shape only (the test plans have no metered component)
        var usage = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday")).StatusCode);

        // cancel; switching a cancelled subscription ends active on the new plan; cancel and restart
        Assert.AreEqual("canceled", (await Json(await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        var switched = await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var after = await Json(switched);
        Assert.AreEqual("active", after.GetProperty("state").GetString());
        Assert.AreEqual(handleB, after.GetProperty("planHandle").GetString());

        Assert.AreEqual("canceled", (await Json(await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        Assert.AreEqual("active", (await Json(await Shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Shopper.PostAsync($"api/subscriptions/{id}/restart", null)).StatusCode);

        // staff set the next billing date
        var target = DateTime.UtcNow.Date.AddDays(40);
        var set = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, set.StatusCode, await set.Content.ReadAsStringAsync());
        var nextBilling = (await Json(set)).GetProperty("nextBillingAt").GetDateTimeOffset();
        Assert.AreEqual(target.Date, nextBilling.Date);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // clean up
        await Shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task CurrencyPriceIsRefusedWithAReasonWhenTheCurrencyIsNotOnTheSite()
    {
        var plan = await CreatePlanAsync();
        var response = await Admin.PostAsJsonAsync($"api/admin/plans/{plan.GetProperty("id").GetInt32()}/currency-prices",
            new { currency = "ZZZ", price = 5 });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("Message").GetString()));
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 5 })).StatusCode);
    }
}
