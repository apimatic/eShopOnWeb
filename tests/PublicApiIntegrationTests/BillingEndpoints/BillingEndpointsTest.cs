using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (credentials from user-secrets / the sandbox environment variables).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly string ShopperA = $"shopper-a-{Guid.NewGuid():N}@example.com";
    private static readonly string ShopperB = $"shopper-b-{Guid.NewGuid():N}@example.com";

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Anonymous() => ProgramTest.NewClient;
    private static HttpClient Shopper(string name) => Client(ApiTokenHelper.GetUserToken(name));
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Anonymous().GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Anonymous().PostAsJsonAsync("api/subscriptions", new { planHandle = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Shopper(ShopperA);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task RejectsBadInput()
    {
        var admin = Admin();
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 99999 }), HttpStatusCode.UnprocessableEntity);
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "", monthlyPrice = 1, brandId = 1 }), HttpStatusCode.BadRequest);
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1.234, brandId = 1 }), HttpStatusCode.BadRequest);
        await Json(await Shopper(ShopperA).PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan-handle" }), HttpStatusCode.NotFound);
        await Json(await Shopper(ShopperA).GetAsync("api/subscriptions/1/usage?date=2024-13-40"), HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstSandbox()
    {
        var admin = Admin();
        var a = Shopper(ShopperA);
        var b = Shopper(ShopperB);

        // staff add plans in a catalog brand
        string NewName() => $"Test plan {Guid.NewGuid():N}"[..20];
        var nameOne = NewName();
        var planOne = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = nameOne, monthlyPrice = 5.00m, brandId = 1 }), HttpStatusCode.Created);
        var planTwo = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = NewName(), monthlyPrice = 7.50m, brandId = 1 }), HttpStatusCode.Created);
        var handleOne = planOne.GetProperty("handle").GetString()!;
        var handleTwo = planTwo.GetProperty("handle").GetString()!;
        Assert.AreEqual(5.00m, planOne.GetProperty("price").GetDecimal());

        // a duplicate plan name for the brand is refused
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = nameOne.ToUpperInvariant(), monthlyPrice = 5.00m, brandId = 1 }), HttpStatusCode.Conflict);

        // the shopper sees both plans
        var plans = await Json(await a.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = new List<string>();
        foreach (var p in plans.GetProperty("plans").EnumerateArray()) handles.Add(p.GetProperty("handle").GetString()!);
        CollectionAssert.IsSubsetOf(new[] { handleOne, handleTwo }, handles);

        // subscribe to both plans (several at once), not twice to one
        var subOne = await Json(await a.PostAsJsonAsync("api/subscriptions", new { planHandle = handleOne }), HttpStatusCode.Created);
        var subTwo = await Json(await a.PostAsJsonAsync("api/subscriptions", new { planHandle = handleTwo }), HttpStatusCode.Created);
        await Json(await a.PostAsJsonAsync("api/subscriptions", new { planHandle = handleOne }), HttpStatusCode.Conflict);
        var idOne = subOne.GetProperty("id").GetInt32();
        var idTwo = subTwo.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idOne, idTwo);

        // the page reports paid = owes nothing
        var page = await Json(await a.GetAsync($"api/subscriptions/{idOne}"), HttpStatusCode.OK);
        Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

        // another shopper cannot see, touch or probe it
        await Json(await b.GetAsync($"api/subscriptions/{idOne}"), HttpStatusCode.NotFound);
        await Json(await b.PostAsync($"api/subscriptions/{idOne}/cancel", null), HttpStatusCode.NotFound);
        await Json(await b.GetAsync($"api/subscriptions/{idOne}/usage?date=2025-01-01"), HttpStatusCode.NotFound);
        await Json(await b.PostAsJsonAsync($"api/subscriptions/{idOne}/switch", new { planHandle = handleTwo }), HttpStatusCode.NotFound);

        // usage for a day (nothing recorded: zero)
        var usage = await Json(await a.GetAsync($"api/subscriptions/{idOne}/usage?date=2025-01-15"), HttpStatusCode.OK);
        Assert.AreEqual(0m, usage.GetProperty("total").GetDecimal());

        // switching onto a plan already held is refused
        await Json(await a.PostAsJsonAsync($"api/subscriptions/{idOne}/switch", new { planHandle = handleTwo }), HttpStatusCode.Conflict);

        // cancel, switch the cancelled subscription, restart
        var cancelled = await Json(await a.PostAsync($"api/subscriptions/{idTwo}/cancel", null), HttpStatusCode.OK);
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        var planThree = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = NewName(), monthlyPrice = 9m, brandId = 1 }), HttpStatusCode.Created);
        var handleThree = planThree.GetProperty("handle").GetString()!;
        var switched = await Json(await a.PostAsJsonAsync($"api/subscriptions/{idTwo}/switch", new { planHandle = handleThree }), HttpStatusCode.OK);
        Assert.AreEqual(handleThree, switched.GetProperty("planHandle").GetString());
        var restarted = await Json(await a.PostAsync($"api/subscriptions/{idTwo}/restart", null), HttpStatusCode.OK);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());

        // next billing date: staff set it, the subscription shows it
        var when = DateTime.UtcNow.Date.AddDays(40).ToString("yyyy-MM-dd");
        await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idOne}/next-billing-date", new { date = when }), HttpStatusCode.OK);
        var after = await Json(await a.GetAsync($"api/subscriptions/{idOne}"), HttpStatusCode.OK);
        Assert.AreEqual(when, after.GetProperty("currentPeriodEndsAt").GetDateTimeOffset().ToString("yyyy-MM-dd"));
        await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idOne}/next-billing-date", new { date = "2001-01-01" }), HttpStatusCode.UnprocessableEntity);
        await Json(await admin.PutAsJsonAsync("api/admin/subscriptions/2147483000/next-billing-date", new { date = when }), HttpStatusCode.NotFound);

        // pause / resume
        var paused = await Json(await a.PostAsync($"api/subscriptions/{idOne}/pause", null), HttpStatusCode.OK);
        Assert.IsTrue(paused.GetProperty("state").GetString() is "on_hold" or "paused");
        var resumed = await Json(await a.PostAsync($"api/subscriptions/{idOne}/resume", null), HttpStatusCode.OK);
        Assert.IsFalse(resumed.GetProperty("state").GetString() is "on_hold" or "paused");

        // currency price: an unknown plan and an unsupported currency are refused with a reason
        await Json(await admin.PostAsJsonAsync("api/admin/plans/2147483000/currency-prices", new { currency = "EUR", price = 5 }), HttpStatusCode.NotFound);
        var planOneId = planOne.GetProperty("id").GetInt32();
        var refused = await Json(await admin.PostAsJsonAsync($"api/admin/plans/{planOneId}/currency-prices", new { currency = "ZZZ", price = 5 }), HttpStatusCode.BadRequest);
        var message = refused.GetProperty("Message").GetString()!;
        Console.WriteLine("currency refusal: " + message);

        // when the site has another currency enabled, price the plan in it (and a repeat is refused)
        var enabled = message[(message.LastIndexOf("enabled: ", StringComparison.Ordinal) + 9)..].TrimEnd('.');
        if (enabled != "none")
        {
            var currency = enabled.Split(", ")[0];
            var priced = await Json(await admin.PostAsJsonAsync($"api/admin/plans/{planOneId}/currency-prices", new { currency, price = 6 }), HttpStatusCode.OK);
            Assert.AreEqual(currency, priced.GetProperty("currency").GetString());
            Console.WriteLine("currency price: " + priced);
            await Json(await admin.PostAsJsonAsync($"api/admin/plans/{planOneId}/currency-prices", new { currency, price = 6 }), HttpStatusCode.Conflict);
        }
    }
}
