using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using System;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;


namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task ReturnsUnauthorizedGivenNoToken()
    {
        var client = ProgramTest.NewClient;
        var response = await client.PostAsync("api/subscriptions",
            new StringContent("""{"productHandle":"eshop-pro"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsNotFoundGivenUnknownPlanHandle()
    {
        MaxioLiveTestGate.Require();

        var token = ApiTokenHelper.GetNormalUserToken();
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsync("api/subscriptions",
            new StringContent("""{"productHandle":"no-such-plan-handle"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// The hero flow against the live sandbox: subscribe to the first offered plan,
    /// subscribe again (must be idempotent — same subscription, HTTP 200), and see the
    /// subscription reflected in GET /api/my-subscriptions. Cleans up the created
    /// Maxio customer/subscription afterwards so repeated runs stay deterministic.
    /// </summary>
    [TestMethod]
    public async Task SubscribeFlow_IsIdempotent_AndReflectedInMySubscriptions()
    {
        MaxioLiveTestGate.Require();

        var token = ApiTokenHelper.GetNormalUserToken();
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1) Pick any plan from the configured family (works against any catalog).
        var plansResponse = await client.GetAsync("api/subscription-plans");
        plansResponse.EnsureSuccessStatusCode();
        var plans = (await plansResponse.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.IsTrue(plans.SubscriptionPlans.Count > 0, "No plans available to subscribe to.");
        var planHandle = plans.SubscriptionPlans[0].Handle;

        // 2) Subscribe. 201 = created, 200 = already existed from an earlier run.
        var body = JsonSerializer.Serialize(new { productHandle = planHandle });
        var first = await client.PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.IsTrue(
            first.StatusCode == HttpStatusCode.Created || first.StatusCode == HttpStatusCode.OK,
            $"Unexpected status {(int)first.StatusCode}: {await first.Content.ReadAsStringAsync()}");
        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.IsNotNull(firstModel.Subscription);
        Assert.AreEqual(planHandle, firstModel.Subscription.PlanHandle);
        Assert.AreEqual("active", firstModel.Subscription.State);
        Assert.IsTrue(firstModel.Subscription.PriceInCents >= 0);
        Assert.IsNotNull(firstModel.Subscription.NextBillingAt, "Next billing date must be confirmed back to the user.");

        // 3) Subscribe again — idempotent: same subscription, HTTP 200, nothing duplicated.
        var second = await client.PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.AreEqual(firstModel.Subscription.Id, secondModel.Subscription.Id);

        try
        {
            // 4) The subscription is reflected in the user's account.
            var mySubs = await client.GetAsync("api/my-subscriptions");
            mySubs.EnsureSuccessStatusCode();
            var mySubsModel = (await mySubs.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
            Assert.IsTrue(
                mySubsModel.Subscriptions.Exists(s => s.Id == firstModel.Subscription.Id),
                "The new subscription should be listed under GET /api/my-subscriptions.");
        }
        finally
        {
            await MaxioSandboxCleanup.PurgeAsync(firstModel.Subscription);
        }
    }
}