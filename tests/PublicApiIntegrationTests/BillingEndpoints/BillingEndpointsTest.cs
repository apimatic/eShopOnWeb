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
/// Runs against the Maxio sandbox named by the Maxio:* settings (taken from the MAXIO_* environment
/// variables by <see cref="ProgramTest"/>). Nothing here stubs Maxio.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    // ---- access rules ------------------------------------------------------------------------

    [TestMethod]
    public async Task PlansNeedASignedInCaller()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var shopper = Shopper();
        var create = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, create.StatusCode);
        var price = await shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, price.StatusCode);
        var date = await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    // ---- refusals the app owns ---------------------------------------------------------------

    [TestMethod]
    public async Task SubscribingToAPlanThatIsNotOfferedIsRefused()
    {
        var response = await Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not a plan");
    }

    [TestMethod]
    public async Task NewPlanNeedsABrandFromTheCatalogAndAValidPrice()
    {
        var admin = Admin();
        var noBrand = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Ghost", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, noBrand.StatusCode);
        var badPrice = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Ghost", monthlyPrice = 0, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, badPrice.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await Shopper().GetAsync("api/subscriptions/1/usage?date=10-12-2026");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceForAPlanThatIsNotOfferedIsNotFound()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 3 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- metered usage for a day -------------------------------------------------------------

    [TestMethod]
    public async Task UsageIsReportedForTheDayItWasRecorded()
    {
        var shopper = Shopper();
        // "silver-tier" is a sandbox plan with a metered component
        var subscribe = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "silver-tier" });
        if (subscribe.StatusCode == HttpStatusCode.Conflict)
            Assert.Inconclusive("the shopper already holds silver-tier; usage test needs a fresh subscription");
        Assert.AreEqual(HttpStatusCode.Created, subscribe.StatusCode, await subscribe.Content.ReadAsStringAsync());
        var id = (await Json(subscribe)).GetProperty("id").GetInt32();
        try
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var components = (await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}"))).GetProperty("components");
            Assert.IsTrue(components.GetArrayLength() > 0, "plan has no metered component");
            var componentId = components[0].GetProperty("componentId").GetInt32();

            // another system records usage in Maxio; here the SDK plays that system
            var options = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials
                {
                    Username = Environment.GetEnvironmentVariable("MAXIO_API_KEY")!,
                    Password = "x",
                },
            };
            options.Server.Production.Us.Site = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN")!;
            var maxio = new MaxioAdvancedBilling.MaxioAdvancedBillingClient(new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan }, options);
            await maxio.SubscriptionComponents.CreateUsage(new MaxioAdvancedBilling.Requests.SubscriptionComponents.CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = id,
                ComponentId = componentId,
                Body = new MaxioAdvancedBilling.Models.CreateUsageRequest { Usage = new MaxioAdvancedBilling.Models.CreateUsage { Quantity = 7, Memo = "integration test" } },
            });

            // the site keeps its own calendar: the entry lands on exactly one of the days around UTC now
            decimal total = 0;
            var daysWithEntry = 0;
            foreach (var offset in new[] { -1, 0, 1 })
            {
                var day = DateTime.UtcNow.AddDays(offset).ToString("yyyy-MM-dd");
                var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={day}"));
                Assert.IsFalse(usage.GetProperty("truncated").GetBoolean());
                var sum = usage.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal());
                if (sum > 0) daysWithEntry++;
                total += sum;
            }
            Assert.AreEqual(1, daysWithEntry);
            Assert.AreEqual(7m, total);

            // a day with nothing recorded reports nothing
            var empty = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2001-01-01"));
            Assert.AreEqual(0m, empty.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal()));
        }
        finally
        {
            await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        }
    }

    // ---- the whole shopper life cycle, against the sandbox -----------------------------------

    [TestMethod]
    public async Task ShopperLifecycleAndStaffActions()
    {
        var admin = Admin();
        var shopper = Shopper();

        // staff add two plans under catalog brands
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var planA = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 9.99, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, planA.StatusCode, await planA.Content.ReadAsStringAsync());
        var handleA = (await Json(planA)).GetProperty("handle").GetString()!;
        var planB = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", monthlyPrice = 19.5, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, planB.StatusCode, await planB.Content.ReadAsStringAsync());
        var handleB = (await Json(planB)).GetProperty("handle").GetString()!;

        // the same plan twice is refused
        var duplicate = await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", monthlyPrice = 9.99, brandId = 1 });
        Assert.IsTrue((int)duplicate.StatusCode is 409 or 422, $"duplicate plan answered {(int)duplicate.StatusCode}");

        // both are listed for shoppers
        var plans = await Json(await shopper.GetAsync("api/plans"));
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // subscribe without card details; the shopper owes the first charge, so paid is false
        var subscribe = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, subscribe.StatusCode, await subscribe.Content.ReadAsStringAsync());
        var sub = await Json(subscribe);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean());

        // the same plan again is a conflict; another plan at the same time is fine
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());
        var secondId = (await Json(second)).GetProperty("id").GetInt32();
        Assert.AreNotEqual(id, secondId);

        // a subscription belongs to its shopper only
        var otherUser = await admin.GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, otherUser.StatusCode);

        // pause / resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        Assert.AreEqual("on_hold", (await Json(pause)).GetProperty("state").GetString());
        var pauseAgain = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.Conflict, pauseAgain.StatusCode);
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());
        Assert.AreEqual("active", (await Json(resume)).GetProperty("state").GetString());

        // staff set the next billing date
        var next = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());
        var read = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        StringAssert.StartsWith(read.GetProperty("currentPeriodEndsAt").GetString(), next);
        var past = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, past.StatusCode);

        // switch plans, then cancel, switch the cancelled one, and restart
        var switchToB = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switchToB.StatusCode, await switchToB.Content.ReadAsStringAsync());
        Assert.AreEqual(handleB, (await Json(switchToB)).GetProperty("planHandle").GetString());
        var switchBad = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "no-such-plan-handle" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, switchBad.StatusCode);

        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Json(cancel)).GetProperty("state").GetString());
        var nbdCancelled = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.Conflict, nbdCancelled.StatusCode);

        var switchCancelled = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, switchCancelled.StatusCode, await switchCancelled.Content.ReadAsStringAsync());
        var switched = await Json(switchCancelled);
        Assert.AreEqual(handleA, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        var cancel2 = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel2.StatusCode);
        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        Assert.AreEqual("active", (await Json(restart)).GetProperty("state").GetString());
        var restartActive = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.Conflict, restartActive.StatusCode);

        // tidy up the sandbox
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        await shopper.PostAsync($"api/subscriptions/{secondId}/cancel", null);
    }
}
