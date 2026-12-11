using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PublicApiIntegrationTests.Billing;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _maxio = new FakeMaxio(MaxioTestHost.TestFamilyHandle);
        _factory = MaxioTestHost.Create(_maxio);
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    // ---------------------------------------------------------------- auth

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task GetEndpointsRequireAToken(string route)
    {
        var response = await _factory.CreateClient().GetAsync(route);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresAToken()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    // ---------------------------------------------------------------- plans

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        var model = await ReadAsync<ListSubscriptionPlansResponse>(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        CollectionAssert.AreEquivalent(new[] { "test-pro", "test-basic" }, model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "test-pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(model.Truncated);

        // Configured family handle and the BaseUrl override were used; credentials went as HTTP Basic.
        var request = _maxio.RawRequests.First();
        Assert.AreEqual("maxio.test.invalid", request.RequestUri!.Host);
        StringAssert.Contains(_maxio.Requests.First(), "/product_families/handle:test-family/products.json");
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
    }

    [TestMethod]
    public async Task PlanListReportsTruncationWhenThePageCapIsHit()
    {
        var many = Enumerable.Range(1, 1001).Select(i => new FakeProduct(i, $"plan-{i}", $"Plan {i}", 100 * i));
        var maxio = new FakeMaxio(MaxioTestHost.TestFamilyHandle, many);
        using var factory = MaxioTestHost.Create(maxio);
        var (client, _) = await MaxioTestHost.NewShopperAsync(factory);

        var model = await ReadAsync<ListSubscriptionPlansResponse>(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        Assert.IsTrue(model.Truncated);
        Assert.AreEqual(1000, model.Plans.Count);
        Assert.AreEqual(5, maxio.Requests.Count);
    }

    // ---------------------------------------------------------------- subscribe (hero flow)

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsTheDetails()
    {
        var (client, userName) = await MaxioTestHost.NewShopperAsync(_factory);

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        var model = await ReadAsync<CreateSubscriptionResponse>(response, HttpStatusCode.Created);

        Assert.IsTrue(model.Created);
        Assert.AreEqual("test-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Test Pro", model.Subscription.PlanName);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsNotNull(model.Subscription.NextBillingAt);

        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
        var createBody = JsonDocument.Parse(_maxio.Bodies[_maxio.Requests.FindIndex(r => r.StartsWith("POST /subscriptions.json"))]).RootElement.GetProperty("subscription");
        Assert.AreEqual("test-pro", createBody.GetProperty("product_handle").GetString());
        Assert.AreEqual($"eshop:{userName}:test-pro", createBody.GetProperty("reference").GetString());
        Assert.IsTrue(createBody.GetProperty("customer_id").GetInt32() > 0);
        Assert.AreEqual("remittance", createBody.GetProperty("payment_collection_method").GetString(), "RI site: invoiced, not card-charged");
    }

    [TestMethod]
    public async Task StatementBasedSiteSubscribesWithInvoiceCollection()
    {
        _maxio.RelationshipInvoicingEnabled = false;
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-basic" }), HttpStatusCode.Created);

        var createBody = JsonDocument.Parse(_maxio.Bodies[_maxio.Requests.FindIndex(r => r.StartsWith("POST /subscriptions.json"))]).RootElement.GetProperty("subscription");
        Assert.AreEqual("invoice", createBody.GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task UnknownSiteArchitectureFailsClosedBeforeAnyWrite()
    {
        _maxio.RelationshipInvoicingEnabled = null;
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(0, _maxio.CreateCustomerCalls);
        Assert.AreEqual(0, _maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task MySubscriptionsReflectsTheNewSubscription()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-basic" }), HttpStatusCode.Created);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        var subscription = mine.Subscriptions.Single();
        Assert.AreEqual("test-basic", subscription.PlanHandle);
        Assert.AreEqual(29.00m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNothingForANewShopper()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        Assert.AreEqual(0, mine.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task RepeatedSubscribeIsIdempotent()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        var first = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.Created);
        var second = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.OK);

        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
        Assert.AreEqual(1, _maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickCreatesExactlyOneCustomerAndSubscription()
    {
        _maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(500);
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" })));
        var statuses = responses.Select(r => r.StatusCode).ToList();

        Assert.AreEqual(1, statuses.Count(s => s == HttpStatusCode.Created), string.Join(",", statuses));
        Assert.IsTrue(statuses.All(s => s is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict), string.Join(",", statuses));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.CreateCustomerCalls);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
        Assert.AreEqual(1, _maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task SubscribingToAPlanThatIsNotOfferedIsRefusedBeforeAnyWrite()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);

        foreach (var handle in new[] { "no-such-plan", "test-retired" })
        {
            var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, handle);
        }

        Assert.AreEqual(0, _maxio.CreateCustomerCalls);
        Assert.AreEqual(0, _maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task MissingPlanHandleIsABadRequest()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        var response = await client.PostAsJsonAsync("api/subscriptions", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ProviderRefusalIsReportedAs422AndCanBeRetried()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        _maxio.RejectCreateSubscription = new[] { "Payment profile: cannot be blank." };

        var refused = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual((HttpStatusCode)422, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Payment profile: cannot be blank.");

        // The claim was released: once the provider accepts, the same request succeeds.
        _maxio.RejectCreateSubscription = null;
        await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.Created);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    // ---------------------------------------------------------------- unknown outcomes (connection fails on the write)

    [TestMethod]
    public async Task DroppedResponseAfterCreateIsSettledByReReadingNotReportedAsFailure()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        _maxio.DropCreateSubscriptionResponse = true;

        var model = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.Created);

        Assert.AreEqual("test-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
        Assert.AreEqual(1, _maxio.CreateSubscriptionCalls, "the write must be sent exactly once");

        _maxio.DropCreateSubscriptionResponse = false;
        var again = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.OK);
        Assert.AreEqual(model.Subscription.Id, again.Subscription.Id);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task DroppedResponseAfterCustomerCreateIsSettledByReReading()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        _maxio.DropCreateCustomerResponse = true;

        await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.Created);

        Assert.AreEqual(1, _maxio.CreateCustomerCalls, "the customer create must be sent exactly once");
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ConnectionFailureBeforeTheWriteLandsReleasesTheClaim()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        _maxio.FailCreateSubscriptionBeforeApplying = true;

        var failed = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(1, _maxio.CreateSubscriptionCalls, "a POST must not be resent by the SDK");
        Assert.AreEqual(0, _maxio.SubscriptionCount);

        _maxio.FailCreateSubscriptionBeforeApplying = false;
        await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.Created);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task UnsettleableOutcomeIsPendingThenSettledByTheNextRead()
    {
        var (client, _) = await MaxioTestHost.NewShopperAsync(_factory);
        // Prime the customer so the only write in flight is the subscription.
        _maxio.RejectCreateSubscription = new[] { "not yet" };
        await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        _maxio.RejectCreateSubscription = null;

        _maxio.DropCreateSubscriptionResponse = true;
        _maxio.LookupsFailAfterDroppedCreate = true;
        var pending = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCount);

        // A retry while the outcome is still unknown never creates a second subscription.
        _maxio.DropCreateSubscriptionResponse = false;
        _maxio.LookupsFailAfterDroppedCreate = false;
        var stillPending = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, stillPending.StatusCode, "lookups still down: refuse rather than risk a duplicate");
        Assert.AreEqual(1, _maxio.SubscriptionCount);

        _maxio.LookupsUnavailable = false;
        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);
        Assert.AreEqual(1, mine.Subscriptions.Count);

        var replay = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-pro" }), HttpStatusCode.OK);
        Assert.AreEqual(mine.Subscriptions[0].Id, replay.Subscription.Id);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
        Assert.AreEqual(1, _maxio.CreateSubscriptionCalls - 1 /* the refused one */);
    }

    // ---------------------------------------------------------------- configuration fail-fast

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public async Task HostRefusesToStartWhenARequiredSettingIsMissing(string key)
    {
        using var factory = MaxioTestHost.Create(new FakeMaxio(MaxioTestHost.TestFamilyHandle), s => s[key] = "");

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, key);
        await Task.CompletedTask;
    }

    [TestMethod]
    public void SubdomainIsRequiredOnlyWithoutABaseUrl()
    {
        using var withBaseUrl = MaxioTestHost.Create(new FakeMaxio(MaxioTestHost.TestFamilyHandle), s => s["Maxio:Subdomain"] = "");
        withBaseUrl.CreateClient();

        using var neither = MaxioTestHost.Create(new FakeMaxio(MaxioTestHost.TestFamilyHandle), s => { s["Maxio:Subdomain"] = ""; s["Maxio:BaseUrl"] = ""; });
        var ex = Assert.ThrowsException<OptionsValidationException>(() => neither.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:Subdomain");
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return body.FromJson<T>()!;
    }
}
