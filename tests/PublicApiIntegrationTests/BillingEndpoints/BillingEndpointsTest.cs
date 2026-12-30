using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>These run against the Maxio sandbox named by the Maxio: settings (user-secrets); nothing is stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => As(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => As(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        var response = await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 3, brandId = 999 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribingToAnUnofferedPlanIsRefused()
    {
        var response = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task AnotherShoppersSubscriptionIsNotFound()
    {
        var plan = await NewPlan();
        var created = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });
        var id = (await Json(created)).GetProperty("id").GetInt32();

        var other = As(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
    }

    [TestMethod]
    public async Task UsageDateMustBeADate()
    {
        var plan = await NewPlan();
        var id = (await Json(await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan }))).GetProperty("id").GetInt32();
        var response = await Shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var first = await NewPlan();
        var second = await NewPlan();

        var created = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = first });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var sub = await Json(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a priced plan without a payment is owed");

        // a second request for the same plan is a repeat: the same subscription comes back
        var again = await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = first });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Json(again)).GetProperty("id").GetInt32());

        async Task<string> State(string action)
        {
            var response = await Shopper.PostAsync($"api/subscriptions/{id}/{action}", null);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, action + ": " + await response.Content.ReadAsStringAsync());
            return (await Json(response)).GetProperty("state").GetString()!;
        }

        Assert.AreEqual("on_hold", await State("pause"));
        Assert.AreEqual("active", await State("resume"));
        Assert.AreEqual("canceled", await State("cancel"));

        // a cancelled subscription can be switched, and ends up live on the new plan
        var switched = await Shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = second });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        var body = await Json(switched);
        Assert.AreEqual(second, body.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", body.GetProperty("state").GetString());
    }

    private static async Task<string> NewPlan()
    {
        var name = "Test plan " + Guid.NewGuid().ToString("N")[..10];
        var response = await Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.25, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("handle").GetString()!;
    }
}
