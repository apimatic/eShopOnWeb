using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These talk to the Maxio sandbox through the real SDK (credentials come from the Maxio: configuration
/// section, e.g. user-secrets). Nothing about Maxio is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => ClientFor(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Shopper.GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.IsTrue(body.GetProperty("plans").GetArrayLength() > 0);
        Assert.IsFalse(body.GetProperty("partial").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanAnswers404()
    {
        var response = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsABrandInTheCatalog()
    {
        var response = await Admin.PostAsJsonAsync("/api/admin/plans", new { name = "Ghost", monthlyPrice = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task BadInputsAnswer400()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Shopper.GetAsync("/api/subscriptions/1/usage?date=not-a-date")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Admin.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "soon" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Admin.PostAsJsonAsync("/api/admin/plans", new { name = "Cheap", monthlyPrice = -1, brandId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var plans = (await Json(await Shopper.GetAsync("/api/plans"))).GetProperty("plans").EnumerateArray().ToList();
        var first = plans.First(p => p.GetProperty("monthlyPrice").GetDecimal() > 0);
        var second = plans.First(p => p.GetProperty("handle").GetString() != first.GetProperty("handle").GetString()
                                      && p.GetProperty("monthlyPrice").GetDecimal() > 0);

        var created = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = first.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("id").GetInt32();

        // the same plan twice is refused; another plan is allowed at the same time
        var again = await Shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = first.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        var page = await Json(await Shopper.GetAsync($"/api/subscriptions/{id}"));
        Assert.IsFalse(page.GetProperty("paid").GetBoolean()); // a paid plan with an unpaid first charge

        // someone else's subscription is not visible
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"/api/subscriptions/{id}")).StatusCode);

        async Task<string?> State(string action)
        {
            var r = await Shopper.PostAsync($"/api/subscriptions/{id}/{action}", null);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            return (await Json(r)).GetProperty("state").GetString();
        }

        Assert.AreEqual("on_hold", await State("pause"));
        Assert.AreEqual("on_hold", await State("pause")); // already paused: answered with what is there
        Assert.AreEqual("active", await State("resume"));
        Assert.AreEqual("canceled", await State("cancel"));
        Assert.AreEqual("active", await State("restart"));
        Assert.AreEqual("canceled", await State("cancel"));

        // switching a cancelled subscription puts it on the new plan
        var switched = await Shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = second.GetProperty("handle").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        var sw = await Json(switched);
        Assert.AreEqual(second.GetProperty("handle").GetString(), sw.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", sw.GetProperty("state").GetString());

        var usage = await Shopper.GetAsync($"/api/subscriptions/{id}/usage?date=2020-01-01");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        var next = await Admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2099-03-01" });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        Assert.IsTrue((await Json(next)).GetProperty("nextBillingAt").GetString()!.StartsWith("2099-03-01"));

        await Shopper.PostAsync($"/api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedAndAnUnreachableProviderAnswers502()
    {
        // Maxio:BaseUrl replaces the derived address verbatim; nothing listens on port 1, so this is a real connection failure.
        var previous = System.Environment.GetEnvironmentVariable("Maxio__BaseUrl");
        System.Environment.SetEnvironmentVariable("Maxio__BaseUrl", "http://127.0.0.1:1");
        try
        {
            using var factory = new WebApplicationFactory<Program>();
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
            var response = await client.GetAsync("/api/plans");
            Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "unknown");
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("Maxio__BaseUrl", previous);
        }
    }
}
