using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private FakeMaxioApplication _app = null!;

    [TestInitialize]
    public void Start() => _app = new FakeMaxioApplication();

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private HttpClient Client(string? token = null)
    {
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Plan(string handle) =>
        new($"{{\"planHandle\":\"{handle}\"}}", Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = _app.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Plan("eshop-pro"))).StatusCode);
        Assert.AreEqual(0, _app.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsOnlyTheFamilysActivePlansWithPrices()
    {
        var response = await Client().GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;

        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsTrue(model.IsComplete);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionThenListsIt()
    {
        var client = Client();

        var response = await client.PostAsync("api/subscriptions", Plan("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(created.Created);
        Assert.AreEqual("eshop-pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingAt);

        // No card is captured, so charges are invoiced: remittance on a Relationship Invoicing site.
        var sent = JsonNode.Parse(_app.Maxio.LastSubscriptionCreateBody!)!["subscription"]!;
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"]);
        Assert.AreEqual("eshop-pro", (string?)sent["product_handle"]);

        var mine = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync())
            .FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSubscribesCreateOneCustomerAndOneSubscription()
    {
        var client = Client();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsync("api/subscriptions", Plan("eshop-pro"))));
        var again = await client.PostAsync("api/subscriptions", Plan("eshop-pro"));

        var all = responses.Append(again).ToArray();
        Assert.IsTrue(all.All(r => r.IsSuccessStatusCode), "every caller gets the success");
        Assert.AreEqual(1, all.Count(r => r.StatusCode == HttpStatusCode.Created));
        var ids = await Task.WhenAll(all.Select(async r => (await r.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription.Id));
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, _app.Maxio.CustomerCreates);
        Assert.AreEqual(1, _app.Maxio.SubscriptionCreates);
        Assert.AreEqual(1, _app.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionDropsAfterTheProviderActedIsReportedAsTheSuccess()
    {
        _app.Maxio.DropNextSubscriptionCreateAfterActing = true;
        var client = Client();

        var response = await client.PostAsync("api/subscriptions", Plan("basic-plan"));
        var repeat = await client.PostAsync("api/subscriptions", Plan("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(1, _app.Maxio.SubscriptionCreates, "the SDK must not resend the create");
        Assert.AreEqual(1, _app.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task UnknownOrArchivedPlanIsRefusedBeforeAnyWrite()
    {
        var client = Client();

        var unknown = await client.PostAsync("api/subscriptions", Plan("no-such-plan"));
        var archived = await client.PostAsync("api/subscriptions", Plan("retired-plan"));

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.AreEqual(0, _app.Maxio.CustomerCreates);
        Assert.AreEqual(0, _app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ProviderRefusalIsReturnedAs422WithTheProvidersReason()
    {
        _app.Maxio.RefuseSubscriptionCreatesWith = new[] { "No payment method was on file for the $299.00 balance" };

        var response = await Client().PostAsync("api/subscriptions", Plan("eshop-pro"));
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(text, "No payment method was on file");
        Assert.AreEqual(0, _app.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAUserMaxioDoesNotKnowAndNeverCreatesACustomer()
    {
        var response = await Client().GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, _app.Maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task SubscriptionsAreScopedToTheCallersToken()
    {
        await Client().PostAsync("api/subscriptions", Plan("eshop-pro"));

        var adminView = (await (await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions"))
            .Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;

        Assert.AreEqual(0, adminView.Subscriptions.Count);
    }
}
