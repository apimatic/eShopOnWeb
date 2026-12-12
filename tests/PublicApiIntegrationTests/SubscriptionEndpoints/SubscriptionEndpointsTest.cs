using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    // ------------------------------------------------------------------ auth

    [TestMethod]
    public async Task AllEndpointsRequireAJwt()
    {
        using var app = new MaxioStubApplication();
        var anonymous = app.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(anonymous, "test-pro")).StatusCode);
        Assert.AreEqual(0, app.Maxio.RequestLines.Count);
    }

    // ------------------------------------------------------------------ plans

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var body = await ReadAsync<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "test-pro", "test-basic" }, body.Plans.Select(p => p.Handle).ToArray());
        var pro = body.Plans.Single(p => p.Handle == "test-pro");
        Assert.AreEqual(29900L, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.AreEqual(1, pro.Interval);
        Assert.IsFalse(body.Truncated);
        // The family is addressed by handle (never a numeric id), with per_page at its maximum.
        Assert.IsTrue(app.Maxio.RequestLines.Any(l => l.StartsWith("GET /product_families/handle:test-family/products.json") && l.Contains("per_page=200")));
    }

    [TestMethod]
    public async Task PlanListStopsAtThePageCapAndSaysSo()
    {
        using var app = new MaxioStubApplication();
        app.Maxio.AlwaysFullProductPages = true;
        var (client, _) = await app.CreateShopperClientAsync();

        var body = await ReadAsync<ListSubscriptionPlansResponse>(await client.GetAsync("api/subscription-plans"));

        Assert.IsTrue(body.Truncated);
        Assert.AreEqual(SubscriptionBillingService.PlanPageCap * SubscriptionBillingService.PlanPageSize, body.Plans.Count);
        Assert.AreEqual(SubscriptionBillingService.PlanPageCap, app.Maxio.RequestLines.Count(l => l.Contains("/products.json")));
    }

    // ------------------------------------------------------------------ subscribe: hero flow

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndShowsItInMySubscriptions()
    {
        using var app = new MaxioStubApplication();
        var (client, userName) = await app.CreateShopperClientAsync();

        var response = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadAsync<SubscribeResponse>(response);
        Assert.IsFalse(body.AlreadySubscribed);
        Assert.AreEqual("test-pro", body.Subscription!.PlanHandle);
        Assert.AreEqual("Test Pro", body.Subscription.PlanName);
        Assert.AreEqual(299.00m, body.Subscription.Price);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.IsNotNull(body.Subscription.NextBillingAt);

        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
        // The customer is keyed by a stable, hashed reference — the e-mail goes in the body, never the reference.
        var customer = JsonNode.Parse(app.Maxio.CreateCustomerBodies.Single())!["customer"]!;
        Assert.AreEqual(SubscriptionBillingService.CustomerReference(userName), (string?)customer["reference"]);
        Assert.AreEqual(userName, (string?)customer["email"]);
        Assert.IsFalse(((string)customer["reference"]!).Contains('@'));
        var subscription = JsonNode.Parse(app.Maxio.CreateSubscriptionBodies.Single())!["subscription"]!;
        Assert.AreEqual("test-pro", (string?)subscription["product_handle"]);
        Assert.IsNotNull((string?)subscription["reference"]);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        var listed = mine.Subscriptions.Single();
        Assert.AreEqual(body.Subscription.SubscriptionId, listed.SubscriptionId);
        Assert.AreEqual("test-pro", listed.PlanHandle);
        Assert.AreEqual("active", listed.State);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWithoutABillingAccount()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, mine.Subscriptions.Count);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnythingIsWritten()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();

        var notOffered = await Subscribe(client, "test-retired");   // archived
        var missing = await Subscribe(client, "no-such-plan");
        var blank = await Subscribe(client, "  ");

        Assert.AreEqual(HttpStatusCode.BadRequest, notOffered.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(0, app.Maxio.CreateSubscriptionCalls);
    }

    // ------------------------------------------------------------------ collection method (no card is collected)

    [DataTestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task SubscriptionIsInvoicedWithTheMethodTheSiteArchitectureAllows(bool relationshipInvoicing, string expected)
    {
        using var app = new MaxioStubApplication();
        app.Maxio.RelationshipInvoicingEnabled = relationshipInvoicing;
        var (client, _) = await app.CreateShopperClientAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "test-pro")).StatusCode);

        var subscription = JsonNode.Parse(app.Maxio.CreateSubscriptionBodies.Single())!["subscription"]!;
        Assert.AreEqual(expected, (string?)subscription["payment_collection_method"]);
    }

    [TestMethod]
    public async Task UnknownSiteArchitectureStopsBeforeAnyWrite()
    {
        using var app = new MaxioStubApplication();
        app.Maxio.RelationshipInvoicingEnabled = null;
        var (client, _) = await app.CreateShopperClientAsync();

        var response = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(0, app.Maxio.CreateSubscriptionCalls);
    }

    // ------------------------------------------------------------------ duplicates

    [TestMethod]
    public async Task SubscribingTwiceReturnsTheExistingSubscription()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();

        var first = await Subscribe(client, "test-pro");
        var second = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var secondBody = await ReadAsync<SubscribeResponse>(second);
        Assert.IsTrue(secondBody.AlreadySubscribed);
        Assert.AreEqual((await ReadAsync<SubscribeResponse>(first)).Subscription!.SubscriptionId, secondBody.Subscription!.SubscriptionId);
        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickReachesMaxioOnce()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        app.Maxio.SubscriptionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Subscribe(client, "test-pro");
        await app.Maxio.SubscriptionPostArrived.Task.WaitAsync(TimeSpan.FromSeconds(20));   // first holds the claim, mid-write
        var second = await Subscribe(client, "test-pro");
        app.Maxio.SubscriptionGate.SetResult();

        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        Assert.IsTrue(second.Headers.RetryAfter is not null);
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ABurstOfConcurrentSubscribesCreatesOneCustomerAndOneSubscription()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        await client.GetAsync("api/subscription-plans");   // warm the host so the requests really overlap

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(client, "test-pro")));

        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict),
            string.Join(",", responses.Select(r => (int)r.StatusCode)));
    }

    [TestMethod]
    public async Task ASecondPlanOfTheSameFamilyIsAConflict()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "test-basic")).StatusCode);
        var second = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        StringAssert.Contains((await ReadAsync<BillingErrorDetails>(second)).Message, "Test Basic");
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task TwoDifferentPlansRequestedAtOnceReachMaxioOnce()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        app.Maxio.SubscriptionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Subscribe(client, "test-basic");
        await app.Maxio.SubscriptionPostArrived.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var second = await Subscribe(client, "test-pro");
        app.Maxio.SubscriptionGate.SetResult();

        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task AnEndedSubscriptionAllowsSubscribingAgain()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        var first = await ReadAsync<SubscribeResponse>(await Subscribe(client, "test-basic"));

        // Canceled in Maxio (e.g. by the merchant): the membership slot is free again.
        var stored = app.Maxio.Subscriptions.Single(s => (int)s.Subscription["id"]! == first.Subscription!.SubscriptionId).Subscription;
        stored["state"] = "canceled";

        var again = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(2, app.Maxio.CreateSubscriptionCalls);
        var references = app.Maxio.CreateSubscriptionBodies.Select(b => (string?)JsonNode.Parse(b)!["subscription"]!["reference"]).Distinct().Count();
        Assert.AreEqual(2, references);
    }

    [TestMethod]
    public async Task ExistingMaxioStateIsReconciledInsteadOfDuplicated()
    {
        // The local (in-memory) store was reset, but Maxio already has this shopper and their subscription.
        using var app = new MaxioStubApplication();
        var (client, userName) = await app.CreateShopperClientAsync();
        var customerId = app.Maxio.SeedCustomer(SubscriptionBillingService.CustomerReference(userName), userName);
        var existing = app.Maxio.SeedSubscription(customerId, "test-pro");

        var response = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync<SubscribeResponse>(response);
        Assert.IsTrue(body.AlreadySubscribed);
        Assert.AreEqual((int)existing["id"]!, body.Subscription!.SubscriptionId);
        Assert.AreEqual(0, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(0, app.Maxio.CreateSubscriptionCalls);

        // ...and a different plan of the same family is refused rather than stacked on top.
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe(client, "test-basic")).StatusCode);
        Assert.AreEqual(0, app.Maxio.CreateSubscriptionCalls);
    }

    // ------------------------------------------------------------------ unknown outcomes (connection fails mid-write)

    [TestMethod]
    public async Task CreateSubscriptionConnectionDropAfterCommitIsSettledByReference()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        app.Maxio.CreateSubscriptionFault = WriteFault.DropAfterCommit;

        var response = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("test-pro", (await ReadAsync<SubscribeResponse>(response)).Subscription!.PlanHandle);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);   // POST never resent
        Assert.IsTrue(app.Maxio.RequestLines.Any(l => l.StartsWith("GET /subscriptions/lookup.json")));
    }

    [TestMethod]
    public async Task CreateSubscriptionConnectionDropBeforeCommitIsUnknownThenResentWithTheSameReference()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        app.Maxio.CreateSubscriptionFault = WriteFault.DropBeforeCommit;

        var first = await Subscribe(client, "test-pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.IsTrue(first.Headers.RetryAfter is not null);

        // An immediate retry re-reads Maxio but does not re-send while the original might still land.
        app.Maxio.CreateSubscriptionFault = WriteFault.None;
        var retry = await Subscribe(client, "test-pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, retry.StatusCode);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);

        // After the claim lease, it is re-sent once, with the same reference.
        app.Clock.Offset = SubscriptionBillingService.ClaimLease + TimeSpan.FromMinutes(1);
        var later = await Subscribe(client, "test-pro");
        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
        Assert.AreEqual(2, app.Maxio.CreateSubscriptionCalls);
        var references = app.Maxio.CreateSubscriptionBodies.Select(b => (string?)JsonNode.Parse(b)!["subscription"]!["reference"]).Distinct().ToList();
        Assert.AreEqual(1, references.Count);
    }

    [TestMethod]
    public async Task CreateCustomerConnectionDropAfterCommitIsSettledByReference()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        app.Maxio.CreateCustomerFault = WriteFault.DropAfterCommit;

        var response = await Subscribe(client, "test-basic");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(29.00m, (await ReadAsync<SubscribeResponse>(response)).Subscription!.Price);
        Assert.AreEqual(1, app.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, app.Maxio.CreateSubscriptionCalls);
    }

    // ------------------------------------------------------------------ refusals

    [TestMethod]
    public async Task MaxioRefusalIsReturnedAndTheClaimReleased()
    {
        using var app = new MaxioStubApplication();
        var (client, _) = await app.CreateShopperClientAsync();
        app.Maxio.CreateSubscriptionFault = WriteFault.Reject422;

        var refused = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var error = await ReadAsync<BillingErrorDetails>(refused);
        CollectionAssert.Contains(error.Errors.ToList(), "A payment profile is required.");

        // The refusal released the claim: once the cause is fixed, the shopper can subscribe.
        app.Maxio.CreateSubscriptionFault = WriteFault.None;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "test-pro")).StatusCode);
        Assert.AreEqual(2, app.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task MissingProductFamilyIsA502WithoutLeakingDetails()
    {
        using var app = new MaxioStubApplication();
        app.Maxio.FamilyHandle = "some-other-family";   // the configured family now 404s at the fake
        var (client, _) = await app.CreateShopperClientAsync();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("MaxioAdvancedBilling"), text);
        Assert.IsFalse(text.Contains("stub.invalid"), text);
    }
}
