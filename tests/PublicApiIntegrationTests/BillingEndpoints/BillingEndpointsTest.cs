using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests of the billing endpoints. They call the real Maxio sandbox named by the Maxio:* settings
/// (user-secrets); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansNeedAToken()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("plans").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task SubscribingToAPlanThatIsNotOfferedIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") }));
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not a plan");
    }

    [TestMethod]
    public async Task ShopperCannotUseAdminRoutes()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = "Azure" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsync("api/admin/plans/1/currency-prices", Json(new { currency = "EUR", price = 1 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json(new { date = "2030-01-01" }))).StatusCode);
    }

    [TestMethod]
    public async Task AdminCannotCreateAPlanForABrandOutsideTheCatalog()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json(new { name = "Nope", monthlyPrice = 5, brand = "Not A Brand" }));
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperAndSubscriptionLifecycleAgainstSandbox()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        // Plans -> subscribe (no card details)
        using var plans = JsonDocument.Parse(await (await shopper.GetAsync("api/plans")).Content.ReadAsStringAsync());
        var handles = new System.Collections.Generic.List<string>();
        foreach (var p in plans.RootElement.GetProperty("plans").EnumerateArray())
            if (p.GetProperty("monthlyPrice").GetDecimal() == 0m) handles.Add(p.GetProperty("handle").GetString()!);
        if (handles.Count < 2) Assert.Inconclusive("The sandbox needs two free plans for the lifecycle test.");

        var created = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = handles[0] }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        using var sub = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = sub.RootElement.GetProperty("id").GetInt32();
        Assert.IsTrue(sub.RootElement.GetProperty("paid").GetBoolean(), "a free plan owes nothing");

        // Somebody else cannot see it
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // Pause / resume / cancel / switch while cancelled / restart
        async Task<string> Post(string verb, object? body = null)
        {
            var r = await shopper.PostAsync($"api/subscriptions/{id}/{verb}", body is null ? null : Json(body));
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            return d.RootElement.GetProperty("state").GetString() + "/" + d.RootElement.GetProperty("planHandle").GetString();
        }

        Assert.AreEqual("on_hold/" + handles[0], await Post("pause"));
        Assert.AreEqual("active/" + handles[0], await Post("resume"));
        Assert.AreEqual("canceled/" + handles[0], await Post("cancel"));
        Assert.AreEqual("active/" + handles[1], await Post("switch", new { planHandle = handles[1] }));
        Assert.AreEqual("canceled/" + handles[1], await Post("cancel"));
        Assert.AreEqual("active/" + handles[1], await Post("restart"));

        // Usage for a day: a valid answer, even when nothing was recorded
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);

        // Staff move the next billing date
        var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var moved = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date", Json(new { date }));
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync());
        StringAssert.Contains(await moved.Content.ReadAsStringAsync(), date);

        await Post("cancel");
    }
}
