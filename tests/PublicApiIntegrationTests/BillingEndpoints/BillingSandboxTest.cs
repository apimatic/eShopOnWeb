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
/// Runs against the real Maxio sandbox site, configured through the Maxio: settings (user-secrets).
/// Nothing is stubbed: every assertion is about what Maxio really answered.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text.Length == 0 ? "{}" : text).RootElement.Clone();
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await Json(response);
        Assert.AreEqual(expected, response.StatusCode, body.ToString());
        return body;
    }

    private static async Task Expect(HttpStatusCode expected, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, text);
        Console.WriteLine($"{(int)expected}: {text}");
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/subscriptions/1")).StatusCode);
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstSandbox()
    {
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // 8. staff add plans; the brand must be one of the catalog's
        await Expect(HttpStatusCode.UnprocessableEntity,
            await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope " + suffix, monthlyPrice = 5.00m, brand = "Not A Brand" }));
        var planA = await Ok(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan A " + suffix, monthlyPrice = 5.00m, brand = ".NET" }), HttpStatusCode.Created);
        var planB = await Ok(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan B " + suffix, monthlyPrice = 9.50m, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        await Expect(HttpStatusCode.Conflict,
            await admin.PostAsJsonAsync("api/admin/plans", new { name = "Plan A " + suffix, monthlyPrice = 5.00m, brand = ".NET" }));

        // 1. the shopper lists plans
        var plans = await Ok(await shopper.GetAsync("api/plans"));
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // 2. subscribe without card details; several plans at once
        await Expect(HttpStatusCode.NotFound, await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" }));
        var subA = await Ok(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var subB = await Ok(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        var idA = subA.GetProperty("id").GetInt32();
        var idB = subB.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, idB);
        await Expect(HttpStatusCode.Conflict, await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }));

        // 3. subscription page, own only
        var page = await Ok(await shopper.GetAsync($"api/subscriptions/{idA}"));
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Console.WriteLine("subscription page: " + page);
        Assert.AreEqual(page.GetProperty("balanceDue").GetDecimal() <= 0, page.GetProperty("paid").GetBoolean());
        await Expect(HttpStatusCode.NotFound, await admin.GetAsync($"api/subscriptions/{idA}"));
        await Expect(HttpStatusCode.NotFound, await admin.PostAsync($"api/subscriptions/{idA}/cancel", null));

        // 4. resume is refused when not paused
        await Expect(HttpStatusCode.Conflict, await shopper.PostAsync($"api/subscriptions/{idB}/resume", null));

        // 10. staff set the next billing date, the subscriber is billed then
        var target = DateTime.UtcNow.Date.AddDays(40);
        var set = await Ok(await admin.PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") }));
        Console.WriteLine("next billing: " + set);
        await Expect(HttpStatusCode.BadRequest, await admin.PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = "2030-02-31" }));
        await Expect(HttpStatusCode.UnprocessableEntity, await admin.PutAsJsonAsync($"api/admin/subscriptions/{idB}/next-billing-date", new { date = "2020-01-01" }));

        // 4. pause and resume
        var paused = await Ok(await shopper.PostAsync($"api/subscriptions/{idB}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        var resumed = await Ok(await shopper.PostAsync($"api/subscriptions/{idB}/resume", null));
        Assert.AreEqual("active", resumed.GetProperty("state").GetString());

        // 6. switch (active)
        var switched = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{idB}/switch", new { planHandle = handleA }));
        Assert.AreEqual(handleA, switched.GetProperty("planHandle").GetString());
        await Expect(HttpStatusCode.Conflict, await shopper.PostAsJsonAsync($"api/subscriptions/{idB}/switch", new { planHandle = handleA }));

        // 5. cancel and restart; 6. switch a cancelled one
        var cancelled = await Ok(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        await Expect(HttpStatusCode.Conflict, await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null));
        var switchedCancelled = await Ok(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switchedCancelled.GetProperty("planHandle").GetString());
        Console.WriteLine("switched cancelled: " + switchedCancelled);
        var restarted = await Ok(await shopper.PostAsync($"api/subscriptions/{idA}/restart", null));
        Console.WriteLine("restarted: " + restarted);
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());
        await Expect(HttpStatusCode.Conflict, await shopper.PostAsync($"api/subscriptions/{idA}/restart", null));

        // 7. usage for a day
        await Expect(HttpStatusCode.BadRequest, await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=yesterday"));
        var usage = await Ok(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"));
        Console.WriteLine("usage: " + usage);
        Assert.IsTrue(usage.GetProperty("complete").GetBoolean());

        // 9. price in another currency
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{planA.GetProperty("id").GetInt32()}/currency-prices", new { currency = "EUR", price = 4.50m });
        Console.WriteLine("currency: " + (int)cur.StatusCode + " " + await cur.Content.ReadAsStringAsync());

        // clean up the sandbox subscriptions
        await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null);
        await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null);
    }
}
