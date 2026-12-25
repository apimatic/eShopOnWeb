using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Maxio = PublicApiIntegrationTests.SubscriptionEndpoints.FakeMaxioHandler;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string PlansUrl = "/api/subscription-plans";
    private const string CreateUrl = "/api/subscriptions";
    private const string MySubscriptionsUrl = "/api/my-subscriptions";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    [TestMethod]
    public async Task AllSubscriptionEndpointsRequireAuthentication()
    {
        await using var factory = new SubscriptionApiFactory();
        using var client = factory.CreateApiClient();

        using var plans = await client.GetAsync(PlansUrl);
        using var create = await client.PostAsJsonAsync(CreateUrl, new { planHandle = Maxio.Monthly.Handle });
        using var subscriptions = await client.GetAsync(MySubscriptionsUrl);

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode, PlansUrl);
        Assert.AreEqual(HttpStatusCode.Unauthorized, create.StatusCode, CreateUrl);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscriptions.StatusCode, MySubscriptionsUrl);
        Assert.AreEqual(0, factory.Maxio.RequestCount, "Anonymous requests should not reach Maxio.");
    }

    [TestMethod]
    public async Task ShopperCanReadPlansAndAnEmptySubscriptionList()
    {
        await using var factory = new SubscriptionApiFactory();
        using var shopper = await factory.CreateShopperClientAsync();

        using var response = await shopper.GetAsync(PlansUrl);
        var plans = (await ReadJsonAsync(response, HttpStatusCode.OK)).GetProperty("plans");
        Assert.AreEqual(2, plans.GetArrayLength());
        AssertPlan(plans, Maxio.Monthly);
        AssertPlan(plans, Maxio.Yearly);
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(shopper)).GetArrayLength());
        Assert.AreEqual(0, factory.Maxio.CustomerPostCount, "A read should not provision a customer.");
        Assert.AreEqual(0, factory.Maxio.SubscriptionPostCount);
    }

    [TestMethod]
    [DataRow("does-not-exist")]
    [DataRow("unrelated")]
    [DataRow("archived")]
    public async Task UnknownOrIneligiblePlansCannotBePurchased(string handle)
    {
        await using var factory = new SubscriptionApiFactory();
        using var shopper = await factory.CreateShopperClientAsync();

        using var response = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = handle });

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.CustomerPostCount);
        Assert.AreEqual(0, factory.Maxio.SubscriptionPostCount);
    }

    [TestMethod]
    public async Task CreationAndListsAreIsolatedByShopperAndPlan()
    {
        await using var factory = new SubscriptionApiFactory();
        using var firstShopper = await factory.CreateShopperClientAsync();
        using var secondShopper = await factory.CreateShopperClientAsync();

        var firstMonthly = await PurchaseAsync(firstShopper, Maxio.Monthly, HttpStatusCode.Created);
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(secondShopper)).GetArrayLength());
        var firstYearly = await PurchaseAsync(firstShopper, Maxio.Yearly, HttpStatusCode.Created);
        var secondMonthly = await PurchaseAsync(secondShopper, Maxio.Monthly, HttpStatusCode.Created);
        Assert.AreNotEqual(firstMonthly, firstYearly);
        Assert.AreNotEqual(firstMonthly, secondMonthly);

        var firstSubscriptions = await GetMySubscriptionsAsync(firstShopper);
        Assert.AreEqual(2, firstSubscriptions.GetArrayLength());
        Assert.AreEqual(firstMonthly, AssertSubscription(FindByPlan(firstSubscriptions, Maxio.Monthly), Maxio.Monthly));
        Assert.AreEqual(firstYearly, AssertSubscription(FindByPlan(firstSubscriptions, Maxio.Yearly), Maxio.Yearly));
        var secondSubscriptions = await GetMySubscriptionsAsync(secondShopper);
        Assert.AreEqual(1, secondSubscriptions.GetArrayLength());
        Assert.AreEqual(secondMonthly, AssertSubscription(secondSubscriptions[0], Maxio.Monthly));

        Assert.AreEqual(2, factory.Maxio.CustomerPostCount);
        Assert.AreEqual(3, factory.Maxio.SubscriptionPostCount);
    }

    [TestMethod]
    public async Task ConcurrentDuplicatesWriteOnceAndReplayTheCreatedSubscription()
    {
        await using var factory = new SubscriptionApiFactory();
        var gate = new Maxio.PostGate();
        factory.Maxio.SubscriptionPostGate = gate;
        using var shopper = await factory.CreateShopperClientAsync();

        var first = PurchaseAsync(shopper, Maxio.Monthly, HttpStatusCode.Created);
        try
        {
            // Keep the first provider POST in flight so the second request cannot be a sequential replay.
            await gate.Entered.Task.WaitAsync(RequestTimeout);
            using var duplicate = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = Maxio.Monthly.Handle })
                .WaitAsync(RequestTimeout);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, duplicate.StatusCode);
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        var created = await first.WaitAsync(RequestTimeout);
        var replay = await PurchaseAsync(shopper, Maxio.Monthly, HttpStatusCode.OK);
        Assert.AreEqual(created, replay);
        Assert.AreEqual(1, factory.Maxio.CustomerPostCount);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPostCount);
    }

    [TestMethod]
    public async Task IndeterminateProviderFailureWithoutRecordNeverReposts()
    {
        await using var factory = new SubscriptionApiFactory();
        factory.Maxio.LoseSubscriptionPost = true;
        using var shopper = await factory.CreateShopperClientAsync();

        using var first = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = Maxio.Monthly.Handle });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPostCount);

        using var retry = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = Maxio.Monthly.Handle });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, retry.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPostCount, "A 500 with no lookup record is not evidence that Maxio rejected the write.");
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(shopper)).GetArrayLength());
    }

    [TestMethod]
    public async Task PendingProviderSubscriptionCanBeReplayedOnceItBecomesActive()
    {
        await using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreatePendingSubscription = true;
        using var shopper = await factory.CreateShopperClientAsync();

        using var first = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = Maxio.Monthly.Handle });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        using var pendingRetry = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = Maxio.Monthly.Handle });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, pendingRetry.StatusCode);

        factory.Maxio.ActivatePendingSubscription();
        await PurchaseAsync(shopper, Maxio.Monthly, HttpStatusCode.OK);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPostCount);
    }

    private static void AssertPlan(JsonElement plans, Maxio.Plan expected)
    {
        var plan = plans.EnumerateArray().Single(item => item.GetProperty("handle").GetString() == expected.Handle);
        Assert.AreEqual(expected.Name, plan.GetProperty("name").GetString());
        Assert.AreEqual(expected.Description, plan.GetProperty("description").GetString());
        Assert.AreEqual(expected.Price, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(Maxio.Currency, plan.GetProperty("currency").GetString());
        Assert.AreEqual(1, plan.GetProperty("interval").GetInt32());
        Assert.AreEqual(expected.IntervalUnit, plan.GetProperty("intervalUnit").GetString());
    }

    private static long AssertSubscription(JsonElement subscription, Maxio.Plan expected)
    {
        var id = subscription.GetProperty("id").GetInt64();
        Assert.IsTrue(id > 0, "Expected a positive subscription ID.");
        Assert.AreEqual(expected.Handle, subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(expected.Name, subscription.GetProperty("planName").GetString());
        Assert.AreEqual(expected.SubscriptionPrice, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(Maxio.Currency, subscription.GetProperty("currency").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(Maxio.PeriodEnd, subscription.GetProperty("nextBillingAt").GetDateTimeOffset());
        return id;
    }

    private static JsonElement FindByPlan(JsonElement subscriptions, Maxio.Plan plan) =>
        subscriptions.EnumerateArray().Single(item => item.GetProperty("planHandle").GetString() == plan.Handle);

    private static async Task<long> PurchaseAsync(HttpClient shopper, Maxio.Plan plan, HttpStatusCode expectedStatus)
    {
        using var response = await shopper.PostAsJsonAsync(CreateUrl, new { planHandle = plan.Handle });
        return AssertSubscription(await ReadJsonAsync(response, expectedStatus), plan);
    }

    private static async Task<JsonElement> GetMySubscriptionsAsync(HttpClient shopper)
    {
        using var response = await shopper.GetAsync(MySubscriptionsUrl);
        return (await ReadJsonAsync(response, HttpStatusCode.OK)).GetProperty("subscriptions");
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.AreEqual(status, response.StatusCode, response.RequestMessage?.RequestUri?.AbsolutePath);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
