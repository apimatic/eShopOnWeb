using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs the billing endpoints against the real Maxio sandbox (credentials come from the Maxio:* configuration,
/// loaded from user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());

    private static async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> Send(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body != null) request.Content = JsonContent.Create(body);
        var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        JsonElement json = default;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try { json = JsonDocument.Parse(raw).RootElement.Clone(); } catch (JsonException) { }
        }
        return (response.StatusCode, json, raw);
    }

    private static async Task<string> NewPlan(string label, decimal price = 12.50m)
    {
        var name = $"{label} {Guid.NewGuid():N}"[..28];
        var created = await Send(Admin(), HttpMethod.Post, "api/admin/plans", new { name, monthlyPrice = price, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, created.Status, created.Raw);
        Assert.AreEqual(1, created.Body.GetProperty("brandId").GetInt32());
        return created.Body.GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task EndpointsRefuseCallersWithoutTheRightRole()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Send(Shopper(), HttpMethod.Post, "api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Send(Shopper(), HttpMethod.Put, "api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).Status);
    }

    [TestMethod]
    public async Task AdminPlanNeedsACatalogBrandAndAValidPrice()
    {
        var unknownBrand = await Send(Admin(), HttpMethod.Post, "api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" });
        Assert.IsTrue((int)unknownBrand.Status is >= 400 and < 500, unknownBrand.Raw);
        var badPrice = await Send(Admin(), HttpMethod.Post, "api/admin/plans", new { name = "Nope", monthlyPrice = 0, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.BadRequest, badPrice.Status, badPrice.Raw);
    }

    [TestMethod]
    public async Task ShopperCannotSubscribeToAPlanTheShopDoesNotOffer()
    {
        var response = await Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { handle = "not-a-plan-we-offer" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.Status, response.Raw);
        var missing = await Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.Status, missing.Raw);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        string planA = await NewPlan("Plan A");
        string planB = await NewPlan("Plan B", 20m);

        // 1. plans
        var plans = await Send(Shopper(), HttpMethod.Get, "api/plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.Status, plans.Raw);
        var handles = plans.Body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { planA, planB }, handles);

        // 2. subscribe, twice to different plans
        var sub = await Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { handle = planA });
        Assert.AreEqual(HttpStatusCode.Created, sub.Status, sub.Raw);
        int id = sub.Body.GetProperty("subscriptionId").GetInt32();
        var second = await Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { handle = planB });
        Assert.AreEqual(HttpStatusCode.Created, second.Status, second.Raw);
        Assert.AreNotEqual(id, second.Body.GetProperty("subscriptionId").GetInt32());

        // 3. page
        var page = await Send(Shopper(), HttpMethod.Get, $"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, page.Status, page.Raw);
        Assert.IsTrue(page.Body.TryGetProperty("paid", out var paid) && paid.ValueKind is JsonValueKind.True or JsonValueKind.False, page.Raw);
        Console.WriteLine("subscription page: " + page.Raw);

        // someone else's subscription is not found
        var other = await Send(Admin(), HttpMethod.Get, $"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.Status, other.Raw);

        // 4. pause / resume
        var pause = await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/pause");
        Console.WriteLine("pause: " + pause.Status + " " + pause.Raw);
        if (pause.Status == HttpStatusCode.OK)
        {
            var resume = await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/resume");
            Assert.AreEqual(HttpStatusCode.OK, resume.Status, resume.Raw);
        }
        else
        {
            Assert.IsTrue((int)pause.Status is >= 400 and < 500, pause.Raw);
        }

        // 7. usage
        var usage = await Send(Shopper(), HttpMethod.Get, $"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.Status, usage.Raw);
        Assert.AreEqual((await Send(Shopper(), HttpMethod.Get, $"api/subscriptions/{id}/usage?date=yesterday")).Status, HttpStatusCode.BadRequest);

        // 10. next billing date (staff)
        var date = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var billing = await Send(Admin(), HttpMethod.Put, $"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Console.WriteLine("next billing: " + billing.Status + " " + billing.Raw);
        Assert.AreEqual(HttpStatusCode.OK, billing.Status, billing.Raw);

        // 6. switch while active
        var switched = await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/switch", new { handle = planB });
        Assert.AreEqual(HttpStatusCode.OK, switched.Status, switched.Raw);
        Assert.AreEqual(planB, switched.Body.GetProperty("plan").GetProperty("handle").GetString());

        // 5. cancel, restart; switch a cancelled subscription
        var cancel = await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/cancel");
        Assert.AreEqual(HttpStatusCode.OK, cancel.Status, cancel.Raw);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/cancel")).Status);

        var switchCancelled = await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/switch", new { handle = planA });
        Console.WriteLine("switch cancelled: " + switchCancelled.Status + " " + switchCancelled.Raw);
        Assert.AreEqual(HttpStatusCode.OK, switchCancelled.Status, switchCancelled.Raw);
        Assert.AreEqual(planA, switchCancelled.Body.GetProperty("plan").GetProperty("handle").GetString());

        var restart = await Send(Shopper(), HttpMethod.Post, $"api/subscriptions/{id}/restart");
        Console.WriteLine("restart: " + restart.Status + " " + restart.Raw);
        Assert.AreEqual(HttpStatusCode.OK, restart.Status, restart.Raw);
        Assert.AreEqual(planA, restart.Body.GetProperty("plan").GetProperty("handle").GetString());
    }

    [TestMethod]
    public async Task PlanCanBePricedInAnotherCurrency()
    {
        string handle = await NewPlan("Currency");
        var plans = await Send(Shopper(), HttpMethod.Get, "api/plans");
        int planId = plans.Body.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == handle).GetProperty("id").GetInt32();

        var unknown = await Send(Admin(), HttpMethod.Post, $"api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 10 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknown.Status, unknown.Raw);

        foreach (var currency in new[] { "EUR", "GBP", "CAD", "AUD" })
        {
            var response = await Send(Admin(), HttpMethod.Post, $"api/admin/plans/{planId}/currency-prices", new { currency, price = 11.25 });
            Console.WriteLine($"{currency}: {response.Status} {response.Raw}");
            if (response.Status == HttpStatusCode.Created)
            {
                Assert.AreEqual(currency, response.Body.GetProperty("currency").GetString());
                return;
            }
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.Status, response.Raw);
        }
        Assert.Inconclusive("The sandbox site has none of the probed currencies enabled.");
    }

    [TestMethod]
    public async Task TheSamePlanCannotBeSubscribedTwiceAtOnce()
    {
        string handle = await NewPlan("Race");
        // Make sure the shopper already has a Maxio customer, so both requests reach the claim together.
        var warmUp = await Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { handle = await NewPlan("Warm") });
        Assert.AreEqual(HttpStatusCode.Created, warmUp.Status, warmUp.Raw);
        var results = await Task.WhenAll(
            Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { handle }),
            Send(Shopper(), HttpMethod.Post, "api/subscriptions", new { handle }));
        var statuses = results.Select(r => r.Status).OrderBy(s => (int)s).ToList();
        Console.WriteLine(string.Join(",", statuses));
        Assert.AreEqual(1, statuses.Count(s => s == HttpStatusCode.Created), string.Join(" | ", results.Select(r => r.Raw)));
        Assert.AreEqual(1, statuses.Count(s => s == HttpStatusCode.Conflict), string.Join(" | ", results.Select(r => r.Raw)));
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsReportedAsUnsettledNotAsDone()
    {
        // A real client aimed at a port nothing listens on: the connection fails, so the write's outcome is unknown.
        var options = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = "unused", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5),
        };
        options.Server.Production.Us.BaseUrl = "http://127.0.0.1:1";
        var gateway = new Microsoft.eShopWeb.PublicApi.Maxio.MaxioGateway(
            new MaxioAdvancedBilling.MaxioAdvancedBillingClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, options));

        int rereads = 0;
        var ex = await Assert.ThrowsExceptionAsync<Microsoft.eShopWeb.PublicApi.Maxio.MaxioException>(() =>
            Microsoft.eShopWeb.PublicApi.Maxio.MaxioGateway.SettleAsync<MaxioAdvancedBilling.Models.Subscription>(
                async () => (await gateway.CallAsync<MaxioAdvancedBilling.Models.SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
                    () => gateway.Client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = 1 }))).Subscription,
                () => { rereads++; return Task.FromResult<MaxioAdvancedBilling.Models.Subscription?>(null); }));
        Assert.AreEqual(1, rereads, "the outcome must be re-read before anything is reported");
        Assert.AreEqual(502, ex.StatusCode);
        StringAssert.Contains(ex.Message, "unknown");
    }
}
