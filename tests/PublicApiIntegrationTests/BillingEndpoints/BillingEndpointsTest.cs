using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>These tests talk to the Maxio sandbox configured through the MAXIO_* environment variables.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireSignIn()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/subscriptions", new { planHandle = "x" })).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task InvalidRequestsAnswerWithAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Nope", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("message").GetString()));

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("/api/subscriptions/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/subscriptions/1/usage?date=yesterday")).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        // staff add two plans to a brand of the catalog
        var suffix = System.Guid.NewGuid().ToString("N")[..8];
        var planA = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "IT A " + suffix, monthlyPrice = 3.25, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.OK, planA.StatusCode, await planA.Content.ReadAsStringAsync());
        var planAJson = await Json(planA);
        var handleA = planAJson.GetProperty("handle").GetString()!;
        var planB = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "IT B " + suffix, monthlyPrice = 4, brandId = 1 });
        var handleB = (await Json(planB)).GetProperty("handle").GetString()!;

        var dup = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "IT A " + suffix, monthlyPrice = 3.25, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        // shoppers see them
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        StringAssert.Contains(plans.GetRawText(), handleA);

        // subscribe; subscribing again to the same plan is refused
        var created = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Json(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA })).StatusCode);

        // another user's subscription looks like it does not exist
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        // paid reflects what is owed
        var shown = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        Assert.AreEqual(shown.GetProperty("balanceInCents").GetInt64() <= 0, shown.GetProperty("paid").GetBoolean());

        async Task<string?> Post(string action)
        {
            var r = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/{action}", new { });
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, action + ": " + await r.Content.ReadAsStringAsync());
            return (await Json(r)).GetProperty("state").GetString();
        }

        Assert.AreEqual("on_hold", await Post("pause"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/pause", new { })).StatusCode);
        Assert.AreEqual("active", await Post("resume"));
        Assert.AreEqual("canceled", await Post("cancel"));

        // switching a cancelled subscription changes the plan, not the state
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var after = await Json(switched);
        Assert.AreEqual(handleB, after.GetProperty("planHandle").GetString());
        Assert.AreEqual("canceled", after.GetProperty("state").GetString());

        Assert.AreEqual("active", await Post("restart"));

        // usage for a day
        var usage = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2026-01-15");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // staff move the next billing date
        var moved = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2099-03-20" });
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        var page = await Json(await shopper.GetAsync($"/api/subscriptions/{id}"));
        StringAssert.StartsWith(page.GetProperty("currentPeriodEndsAt").GetString(), "2099-03-20");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);

        // a currency the site does not define is refused with a reason
        var priced = await admin.PostAsJsonAsync($"/api/admin/plans/{planAJson.GetProperty("id").GetInt32()}/currency-prices", new { currency = "ZZZ", price = 5 });
        Assert.AreEqual(HttpStatusCode.BadRequest, priced.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(priced)).GetProperty("message").GetString()));
    }
}
