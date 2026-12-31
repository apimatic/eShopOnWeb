using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string CreateCustomer = "POST /customers.json";
    private const string CreateSubscription = "POST /subscriptions.json";

    private SubscriptionTestHost _host = null!;

    [TestInitialize]
    public void Initialize() => _host = new SubscriptionTestHost();

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json"));

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RejectsAnonymousCallers()
    {
        var client = _host.AnonymousClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "pro")).StatusCode);
        Assert.AreEqual(0, _host.Billing.Requests.Count);
    }

    [TestMethod]
    public async Task ListsTheFamilysPlansWithoutArchivedOnes()
    {
        var client = await _host.NewShopperClientAsync();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await ReadJson(response)).GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "pro", "basic" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var client = await _host.NewShopperClientAsync();

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await ReadJson(response)).GetProperty("subscription");
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);

        var mine = (await ReadJson(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(), mine[0].GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task ShopperWithoutABillingCustomerHasNoSubscriptions()
    {
        var client = await _host.NewShopperClientAsync();

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadJson(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _host.Billing.Count(CreateCustomer));
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsTheExistingSubscription()
    {
        var client = await _host.NewShopperClientAsync();
        await Subscribe(client, "pro");

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await ReadJson(response)).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(1, _host.Billing.Count(CreateCustomer));
        Assert.AreEqual(1, _host.Billing.Count(CreateSubscription));
    }

    [TestMethod]
    public async Task ADoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var client = await _host.NewShopperClientAsync();
        _host.Billing.SubscriptionCreateDelay = TimeSpan.FromMilliseconds(500);

        var responses = await Task.WhenAll(Subscribe(client, "pro"), Subscribe(client, "pro"), Subscribe(client, "pro"));

        CollectionAssert.AreEquivalent(
            new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(1, _host.Billing.CustomerCount);
        Assert.AreEqual(1, _host.Billing.SubscriptionCount);
    }

    [TestMethod]
    public async Task RefusesAPlanThatIsNotOfferedBeforeWritingAnything()
    {
        var client = await _host.NewShopperClientAsync();

        foreach (var handle in new[] { "nope", "retired", "" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, handle)).StatusCode);
        }

        Assert.AreEqual(0, _host.Billing.Count(CreateCustomer));
        Assert.AreEqual(0, _host.Billing.Count(CreateSubscription));
    }

    [TestMethod]
    public async Task FindsTheSubscriptionWhenTheCreateAnswerIsLost()
    {
        var client = await _host.NewShopperClientAsync();
        _host.Billing.NextSubscriptionCreate = Fault.LoseResponse;

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _host.Billing.Count(CreateSubscription));
        Assert.AreEqual(1, _host.Billing.SubscriptionCount);
    }

    [TestMethod]
    public async Task FindsTheCustomerWhenTheCreateAnswerIsLost()
    {
        var client = await _host.NewShopperClientAsync();
        _host.Billing.NextCustomerCreate = Fault.LoseResponse;

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _host.Billing.Count(CreateCustomer));
        Assert.AreEqual(1, _host.Billing.CustomerCount);
    }

    [TestMethod]
    public async Task HoldsAnUnconfirmedCreateAsPendingUntilItExpires()
    {
        var client = await _host.NewShopperClientAsync();
        _host.Billing.NextSubscriptionCreate = Fault.ConnectionFailure;

        var first = await Subscribe(client, "pro");
        var again = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Conflict, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
        Assert.IsTrue(again.Headers.Contains("Retry-After"));
        Assert.AreEqual(1, _host.Billing.Count(CreateSubscription));

        _host.Clock.Offset = TimeSpan.FromMinutes(3);
        var later = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
        Assert.AreEqual(1, _host.Billing.SubscriptionCount);
    }

    [TestMethod]
    public async Task ReportsARefusalAndAllowsAnotherAttempt()
    {
        var client = await _host.NewShopperClientAsync();
        _host.Billing.NextSubscriptionCreate = Fault.Reject;

        var refused = await Subscribe(client, "pro");
        var retried = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "A payment method is required.");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task DoesNotLeakDetailsWhenTheCredentialsAreRejected()
    {
        var client = await _host.NewShopperClientAsync();
        _host.Billing.RejectCredentials = true;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("billing.invalid") || body.Contains("test-placeholder"), body);
    }
}
