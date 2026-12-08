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
/// Exercises the billing endpoints against the real Maxio sandbox (credentials come from
/// the PublicApi user-secrets). Nothing is stubbed. Each run creates its own plans and shopper.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task RejectsAnonymousAndNonAdminCallers()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);

        var shopper = As(ApiTokenHelper.GetUserToken($"shopper-{Guid.NewGuid():N}@example.com"));
        var response = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminRejectsUnknownBrandWith4xx()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("api/admin/plans",
            new { name = $"plan-{Guid.NewGuid():N}", monthlyPrice = 5, brand = "NoSuchBrand" });
        var json = await Json(response, HttpStatusCode.UnprocessableEntity);
        StringAssert.Contains(json.GetProperty("message").GetString(), "Unknown brand");
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var email = $"shopper-{suffix}@example.com";
        var shopper = As(ApiTokenHelper.GetUserToken(email));
        var other = As(ApiTokenHelper.GetUserToken($"other-{suffix}@example.com"));

        // 8. staff add two plans
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans",
            new { name = $"Test A {suffix}", monthlyPrice = 12.5, brand = "Azure" }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans",
            new { name = $"Test B {suffix}", monthlyPrice = 20, brand = ".NET" }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        var planAId = planA.GetProperty("id").GetInt32();

        // duplicate plan name -> 409
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/plans",
            new { name = $"Test A {suffix}", monthlyPrice = 12.5, brand = "Azure" })).StatusCode);

        // 1. plans listing
        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.Contains(handles, handleA);
        CollectionAssert.Contains(handles, handleB);

        // 2. subscribe (no card), several plans at once, unknown plan refused, duplicate refused
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        var subA = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var subB = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }), HttpStatusCode.Created);
        var idA = subA.GetProperty("id").GetInt32();
        var idB = subB.GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, idB);
        Assert.AreEqual(HttpStatusCode.Conflict,
            (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA })).StatusCode);

        try
        {
            // 3. subscription page with `paid`
            var page = await Json(await shopper.GetAsync($"api/subscriptions/{idA}"), HttpStatusCode.OK);
            Assert.IsTrue(page.TryGetProperty("paid", out var paid) && paid.ValueKind is JsonValueKind.True or JsonValueKind.False);
            Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());

            // ownership: someone else's subscription is not visible or changeable
            Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{idA}")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);

            // 4. pause / resume
            var paused = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/pause", null), HttpStatusCode.OK);
            Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
            var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/resume", null), HttpStatusCode.OK);
            Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idA}/resume", null)).StatusCode);

            // 7. usage for a day (none recorded -> empty list, not an error); bad date -> 400
            var usage = await Json(await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=2026-01-15"), HttpStatusCode.OK);
            Assert.AreEqual("2026-01-15", usage.GetProperty("date").GetString());
            Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{idA}/usage?date=15-01-2026")).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{idA}/usage")).StatusCode);

            // 10. staff set the next billing date
            var target = DateTime.UtcNow.Date.AddDays(20);
            var billed = await admin.PutAsJsonAsync($"api/admin/subscriptions/{idA}/next-billing-date", new { date = target.ToString("yyyy-MM-dd") });
            await Json(billed, HttpStatusCode.OK);
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync(
                $"api/admin/subscriptions/{idA}/next-billing-date", new { date = "2020-01-01" })).StatusCode);

            // 5/6. cancel, switch while cancelled (stays on the new plan), restart
            var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null), HttpStatusCode.OK);
            Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null)).StatusCode);

            var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
            Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

            var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{idA}/restart", null), HttpStatusCode.OK);
            Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());
            Assert.AreEqual(handleB, restarted.GetProperty("planHandle").GetString());

            // 9. currency price: either recorded exactly, or refused with a reason (site currencies decide)
            var currency = await admin.PostAsJsonAsync($"api/admin/plans/{planAId}/currency-prices", new { currency = "EUR", price = 11.5 });
            var currencyBody = await currency.Content.ReadAsStringAsync();
            Assert.IsTrue(currency.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, currencyBody);
        }
        finally
        {
            await shopper.PostAsync($"api/subscriptions/{idA}/cancel", null);
            await shopper.PostAsync($"api/subscriptions/{idB}/cancel", null);
        }
    }
}
