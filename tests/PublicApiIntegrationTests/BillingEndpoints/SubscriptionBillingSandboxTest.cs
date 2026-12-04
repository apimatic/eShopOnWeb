using Microsoft.eShopWeb;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox: the Maxio settings come from user-secrets (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class SubscriptionBillingSandboxTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Read(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task PlansNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotAddPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanBrandMustBeInTheCatalog()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/admin/plans", Json(new { name = "x", monthlyPrice = 1, brand = "No such brand" }));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var tag = Guid.NewGuid().ToString("N")[..8];

        var a = await admin.PostAsync("api/admin/plans", Json(new { name = $"Test A {tag}", monthlyPrice = 12.5, brand = ".NET" }));
        Assert.AreEqual(HttpStatusCode.Created, a.StatusCode);
        var planA = (await Read(a)).GetProperty("handle").GetString();
        var b = await admin.PostAsync("api/admin/plans", Json(new { name = $"Test B {tag}", monthlyPrice = 20, brand = ".NET" }));
        var planB = (await Read(b)).GetProperty("handle").GetString();

        var plans = await shopper.GetAsync("api/plans");
        Assert.IsTrue((await plans.Content.ReadAsStringAsync()).Contains(planA!));

        var created = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var id = (await Read(created)).GetProperty("id").GetInt32();

        // several subscriptions at once, also to the same plan
        var second = await shopper.PostAsync("api/subscriptions", Json(new { planHandle = planA }));
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreNotEqual(id, (await Read(second)).GetProperty("id").GetInt32());

        var page = await Read(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.AreEqual(page.GetProperty("balanceInCents").GetDecimal() <= 0, page.GetProperty("paid").GetBoolean());

        Assert.AreEqual("on_hold", (await Read(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", (await Read(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        Assert.AreEqual("canceled", (await Read(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());

        // switching a cancelled subscription puts it on the new plan
        var switched = await Read(await shopper.PostAsync($"api/subscriptions/{id}/switch", Json(new { planHandle = planB })));
        Assert.AreEqual(planB, switched.GetProperty("planHandle").GetString());

        Assert.AreEqual("active", (await Read(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        var moved = await admin.PutAsync($"api/admin/subscriptions/{id}/next-billing-date",
            Json(new { date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd") }));
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode);

        // somebody else's subscription is not visible
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.GetAsync($"api/subscriptions/{id}")).StatusCode);
    }
}
