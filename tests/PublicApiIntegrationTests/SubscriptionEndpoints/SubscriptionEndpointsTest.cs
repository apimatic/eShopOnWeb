using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PublicApiIntegrationTests.SubscriptionEndpoints.BillingApi;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task RequiresAToken(string path)
    {
        using var api = new BillingApi();

        var response = await api.AnonymousClient().GetAsync(path);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresAToken()
    {
        using var api = new BillingApi();

        var response = await SubscribeAsync(api.AnonymousClient(), "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamilyWithTheConfiguredCredentials()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();

        var response = await shopper.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await ReadJsonAsync(response)).GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299m, plans[1].GetProperty("price").GetDecimal());

        var sent = api.Maxio.Requests.Single();
        Assert.AreEqual("maxio.invalid", sent.Uri.Host);
        Assert.AreEqual("handle:test-family", Uri.UnescapeDataString(sent.Uri.AbsolutePath.Split('/')[2]));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")), sent.Authorization);
    }

    [TestMethod]
    public async Task SubscribingTwiceCreatesOneCustomerAndOneSubscription()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();

        var first = await SubscribeAsync(shopper, "eshop-pro");
        var second = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await ReadJsonAsync(first)).GetProperty("subscription");
        var repeated = await ReadJsonAsync(second);
        Assert.IsTrue(repeated.GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(created.GetProperty("id").GetInt32(),
            repeated.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual("eshop-pro", created.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, created.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", created.GetProperty("state").GetString());
        Assert.AreEqual(2030, created.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.AreEqual(1, api.Maxio.Posts("/customers.json"));
        Assert.AreEqual(1, api.Maxio.Posts("/subscriptions.json"));

        var mine = await ReadJsonAsync(await shopper.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        using var api = new BillingApi();
        api.Maxio.SubscriptionDelay = TimeSpan.FromMilliseconds(500);
        var shopper = await api.NewShopperAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SubscribeAsync(shopper, "eshop-pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict),
            string.Join(",", responses.Select(r => r.StatusCode)));
        Assert.AreEqual(1, api.Maxio.Posts("/customers.json"));
        Assert.AreEqual(1, api.Maxio.Posts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task ASubscriptionStillBeingCreatedIsNeverReportedToAnotherRequest()
    {
        using var api = new BillingApi();
        api.Maxio.ShowsPendingWhileCreating = true;
        api.Maxio.SubscriptionDelay = TimeSpan.FromSeconds(2);
        api.Maxio.SubscriptionFault = Fault.Reject;
        var shopper = await api.NewShopperAsync();

        var first = SubscribeAsync(shopper, "eshop-pro");
        while (api.Maxio.Posts("/subscriptions.json") == 0)
        {
            await Task.Delay(20);
        }
        var second = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await first).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionsAreInvoicedBecauseNoCardIsCaptured()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();

        await SubscribeAsync(shopper, "eshop-pro");

        var sent = api.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/subscriptions.json");
        StringAssert.Contains(sent.Body, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();
        await SubscribeAsync(shopper, "eshop-pro");
        api.Maxio.Subscriptions.Single().State = "canceled";

        var again = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(2, api.Maxio.Subscriptions.Count);
        Assert.AreEqual(1, api.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task UnknownPlanIsRefusedBeforeAnyWrite()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();

        var response = await SubscribeAsync(shopper, "old-plan");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(api.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task MissingPlanHandleIsABadRequest()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();

        var response = await SubscribeAsync(shopper, " ");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListingSubscriptionsCreatesNothing()
    {
        using var api = new BillingApi();
        var shopper = await api.NewShopperAsync();

        var response = await shopper.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadJsonAsync(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.IsFalse(api.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task CustomerCreatedButConnectionLostIsFoundByReference()
    {
        using var api = new BillingApi();
        api.Maxio.CustomerFault = Fault.DropAfterWrite;
        var shopper = await api.NewShopperAsync();

        var response = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("/customers.json"));
        Assert.AreEqual(1, api.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task SubscriptionCreatedButConnectionLostIsFoundByReference()
    {
        using var api = new BillingApi();
        api.Maxio.SubscriptionFault = Fault.DropAfterWrite;
        var shopper = await api.NewShopperAsync();

        var response = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("/subscriptions.json"));
        Assert.AreEqual(1, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UnconfirmedSubscriptionIsNotSentAgainStraightAway()
    {
        using var api = new BillingApi();
        api.Maxio.SubscriptionFault = Fault.DropBeforeWrite;
        var shopper = await api.NewShopperAsync();

        var first = await SubscribeAsync(shopper, "eshop-pro");
        api.Maxio.SubscriptionFault = Fault.None;
        var retry = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task RejectedSubscriptionReportsWhyAndCanBeRetried()
    {
        using var api = new BillingApi();
        api.Maxio.SubscriptionFault = Fault.Reject;
        var shopper = await api.NewShopperAsync();

        var rejected = await SubscribeAsync(shopper, "eshop-pro");
        api.Maxio.SubscriptionFault = Fault.None;
        var retry = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "No payment method on file");
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
    }

    [TestMethod]
    public async Task RejectedCustomerLeavesNoSubscription()
    {
        using var api = new BillingApi();
        api.Maxio.CustomerFault = Fault.Reject;
        var shopper = await api.NewShopperAsync();

        var response = await SubscribeAsync(shopper, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Posts("/subscriptions.json"));
    }
}
