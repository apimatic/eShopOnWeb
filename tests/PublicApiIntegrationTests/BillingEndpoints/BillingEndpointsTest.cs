using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox site named by the MAXIO_* environment variables. Nothing is stubbed.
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

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());
    // The seeded administrator account used without its role is just another shopper.
    private static HttpClient OtherShopper() => Client(ApiTokenHelper.GetAdminAsShopperToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task RejectsAnonymousAndNonAdminCallers()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscriptions/1")).StatusCode);

        var shopper = Shopper();
        var body = JsonContent.Create(new { name = "x", monthlyPrice = 1m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/admin/plans", body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/admin/plans/1/currency-prices", JsonContent.Create(new { currency = "EUR", price = 1m }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsync("api/admin/subscriptions/1/next-billing-date", JsonContent.Create(new { date = "2099-01-01" }))).StatusCode);
    }

    [TestMethod]
    public async Task AnswersFourHundredsWithAReasonWhenTheAppCannotCarryOutTheRequest()
    {
        var admin = Admin();
        var shopper = Shopper();

        var noBrand = await admin.PostAsync("api/admin/plans", JsonContent.Create(new { name = "Zed", monthlyPrice = 5m, brand = "No Such Brand" }));
        var json = await Json(noBrand, HttpStatusCode.UnprocessableEntity);
        StringAssert.Contains(json.GetProperty("Message").GetString(), "brand");

        var badPrice = await admin.PostAsync("api/admin/plans", JsonContent.Create(new { name = "Zed", monthlyPrice = 0m, brand = "Azure" }));
        await Json(badPrice, HttpStatusCode.BadRequest);

        var unknownPlan = await shopper.PostAsync("api/subscriptions", JsonContent.Create(new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") }));
        await Json(unknownPlan, HttpStatusCode.UnprocessableEntity);

        var badDate = await shopper.GetAsync("api/subscriptions/1/usage?date=yesterday");
        await Json(badDate, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstTheSandbox()
    {
        var admin = Admin();
        var shopper = Shopper();
        var other = OtherShopper();
        var tag = Guid.NewGuid().ToString("N")[..8];

        // F8: staff add two plans for catalog brands
        var planA = await Json(await admin.PostAsync("api/admin/plans",
            JsonContent.Create(new { name = "Basic " + tag, monthlyPrice = 9.99m, brand = "Azure" })), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsync("api/admin/plans",
            JsonContent.Create(new { name = "Plus " + tag, monthlyPrice = 19.5m, brand = ".NET" })), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(9.99m, planA.GetProperty("monthlyPrice").GetDecimal());

        // duplicate plan -> 409
        await Json(await admin.PostAsync("api/admin/plans",
            JsonContent.Create(new { name = "Basic " + tag, monthlyPrice = 9.99m, brand = "Azure" })), HttpStatusCode.Conflict);

        // F1: both are on offer
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // F9: price in another currency (the sandbox site decides which extra currencies exist)
        var planAId = planA.GetProperty("planId").GetInt32();
        var eur = await admin.PostAsync($"api/admin/plans/{planAId}/currency-prices", JsonContent.Create(new { currency = "EUR", price = 8m }));
        var eurText = await eur.Content.ReadAsStringAsync();
        Assert.IsTrue(eur.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, eurText);
        if (eur.StatusCode == HttpStatusCode.UnprocessableEntity)
            StringAssert.Contains(eurText, "currenc", StringComparison.OrdinalIgnoreCase);

        // F2: subscribe without card; several plans at once
        var subA = await Json(await shopper.PostAsync("api/subscriptions", JsonContent.Create(new { planHandle = handleA })), HttpStatusCode.OK);
        var subB = await Json(await shopper.PostAsync("api/subscriptions", JsonContent.Create(new { planHandle = handleB })), HttpStatusCode.OK);
        var idA = subA.GetProperty("subscriptionId").GetInt32();
        var idB = subB.GetProperty("subscriptionId").GetInt32();
        Assert.AreNotEqual(idA, idB);
        try
        {
            // same plan again -> 409
            await Json(await shopper.PostAsync("api/subscriptions", JsonContent.Create(new { planHandle = handleA })), HttpStatusCode.Conflict);

            // F3: page, with paid = nothing owed
            var page = await Json(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
            Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
            Assert.AreEqual(page.GetProperty("balanceInCents").GetInt64() <= 0, page.GetProperty("paid").GetBoolean());

            // another shopper cannot see or touch it
            Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);

            // F4: pause / resume
            var paused = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.OK);
            Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
            await Json(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.Conflict);
            var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/resume", null), HttpStatusCode.OK);
            Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());

            // F10: staff set the next billing date
            var date = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
            var billed = await admin.PutAsync($"api/admin/subscriptions/{idA}/next-billing-date", JsonContent.Create(new { date }));
            var billedText = await billed.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, billed.StatusCode, billedText);
            StringAssert.Contains(billedText, date);
            await Json(await admin.PutAsync($"api/admin/subscriptions/{idA}/next-billing-date", JsonContent.Create(new { date = "2001-01-01" })),
                HttpStatusCode.UnprocessableEntity);

            // F7: usage for a day (this plan has no metered component, so the day is empty but valid)
            var usage = await Json(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
            Assert.AreEqual(0, usage.GetProperty("components").GetArrayLength());

            // F6: switch plan
            var switched = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/switch", JsonContent.Create(new { planHandle = handleB })), HttpStatusCode.OK);
            Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());
            await Json(await shopper.PostAsync($"api/subscriptions/{idA}/switch", JsonContent.Create(new { planHandle = handleB })), HttpStatusCode.Conflict);

            // F5: cancel / restart; switch while cancelled
            var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK);
            Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
            await Json(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.Conflict);
            var backToA = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/switch", JsonContent.Create(new { planHandle = handleA })), HttpStatusCode.OK);
            Assert.AreEqual(handleA, backToA.GetProperty("planHandle").GetString());
            Assert.AreEqual("canceled", backToA.GetProperty("state").GetString());
            var restarted = await shopper.PostAsync($"api/subscriptions/{idA}/restart", null);
            var restartedText = await restarted.Content.ReadAsStringAsync();
            Assert.IsTrue(restarted.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, restartedText);
            if (restarted.StatusCode == HttpStatusCode.OK)
                Assert.AreNotEqual("canceled", JsonDocument.Parse(restartedText).RootElement.GetProperty("state").GetString());
        }
        finally
        {
            // leave the sandbox tidy: end both subscriptions (a conflict just means already ended)
            await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null);
            await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null);
        }
    }
}
