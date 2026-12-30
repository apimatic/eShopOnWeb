using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTest
{
    private static readonly BillingCustomerIdentity Shopper =
        new("eshop-user-test-1", "demouser@microsoft.com", "demouser", "eShopOnWeb");

    private static MaxioSubscriptionBillingService CreateService(FakeMaxio fake, int budgetSeconds = 30)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = new RetryOptions { Delay = TimeSpan.FromMilliseconds(1), MaxJitter = TimeSpan.Zero },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, options);

        var settings = new MaxioSettings
        {
            ApiKey = "test-key", BaseUrl = "https://maxio.test", ProductFamilyHandle = "test-family",
            CallBudgetSeconds = budgetSeconds, PlanCacheSeconds = 60,
        };
        return new MaxioSubscriptionBillingService(client, new KeyedTurns(), new MemoryCache(new MemoryCacheOptions()),
            Options.Create(settings), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    [TestMethod]
    public async Task PlansExcludeArchivedProducts()
    {
        var service = CreateService(FakeMaxio.WithCatalog());

        var catalog = await service.GetPlansAsync(CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan", "card-plan" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(catalog.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndInvoiceBilledSubscription()
    {
        var fake = FakeMaxio.WithCatalog();
        var service = CreateService(fake);

        var outcome = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(outcome.Created);
        Assert.AreEqual("eshop-pro", outcome.Subscription.PlanHandle);
        Assert.AreEqual("active", outcome.Subscription.State);
        Assert.AreEqual(29900, outcome.Subscription.PriceInCents);
        Assert.IsNotNull(outcome.Subscription.NextBillingAt);
        Assert.AreEqual("remittance", outcome.Subscription.PaymentCollectionMethod);
        Assert.AreEqual(Shopper.Reference, fake.Customers.Single().Reference);
    }

    [TestMethod]
    public async Task SubscribeUsesInvoiceCollectionOnStatementSites()
    {
        var fake = FakeMaxio.WithCatalog();
        fake.RelationshipInvoicing = false;

        var outcome = await CreateService(fake).SubscribeAsync(Shopper, "basic-plan", CancellationToken.None);

        Assert.AreEqual("invoice", outcome.Subscription.PaymentCollectionMethod);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesMakeOneCustomerAndOneSubscription()
    {
        var fake = FakeMaxio.WithCatalog();
        fake.WriteDelay = TimeSpan.FromMilliseconds(100);
        var service = CreateService(fake);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None)));
        var again = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(1, fake.Count("POST", "/customers.json"));
        Assert.AreEqual(1, fake.Count("POST", "/subscriptions.json"));
        Assert.AreEqual(1, outcomes.Select(o => o.Subscription.Id).Append(again.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, outcomes.Count(o => o.Created));
        Assert.IsFalse(again.Created);
    }

    [TestMethod]
    public async Task SubscribeReusesCustomerCreatedElsewhereWhenCreateIsRefused()
    {
        var fake = FakeMaxio.WithCatalog();
        var lookups = 0;
        // The first lookup misses (another instance is creating the customer); the create is then refused as taken.
        fake.Intercept = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/customers/lookup.json" && Interlocked.Increment(ref lookups) == 1)
            {
                fake.AddCustomer(Shopper.Reference);
                return FakeMaxio.Empty(404);
            }
            return null;
        };

        var outcome = await CreateService(fake).SubscribeAsync(Shopper, "basic-plan", CancellationToken.None);

        Assert.IsTrue(outcome.Created);
        Assert.AreEqual(1, fake.Customers.Count);
    }

    [TestMethod]
    public async Task SubscribeSettlesALostCreateResponseByReference()
    {
        var fake = FakeMaxio.WithCatalog();
        // The subscription is created at Maxio, but the connection drops before the answer arrives.
        fake.AfterWrite = (request, _) => request.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? throw new HttpRequestException("connection reset")
            : null;

        var outcome = await CreateService(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(fake.Subscriptions.Single().Id, outcome.Subscription.Id);
        Assert.AreEqual(1, fake.Count("POST", "/subscriptions.json"), "a POST must never be resent");
    }

    [TestMethod]
    public async Task SubscribeReturnsExistingLiveSubscriptionWithoutWriting()
    {
        var fake = FakeMaxio.WithCatalog();
        var customer = fake.AddCustomer(Shopper.Reference);
        var existing = fake.AddSubscription(customer, "eshop-pro");

        var outcome = await CreateService(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(outcome.Created);
        Assert.AreEqual(existing.Id, outcome.Subscription.Id);
        Assert.AreEqual(0, fake.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ResubscribeAfterCancelUsesAFreshReference()
    {
        var fake = FakeMaxio.WithCatalog();
        var service = CreateService(fake);
        var first = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);
        await service.CancelAsync(Shopper, first.Subscription.Id, CancellationToken.None);

        var second = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(second.Created);
        Assert.AreNotEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(2, fake.Subscriptions.Select(s => s.Reference).Distinct().Count());
    }

    [TestMethod]
    public async Task SubscribeRejectsPlansNotOffered()
    {
        var service = CreateService(FakeMaxio.WithCatalog());

        var unknown = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "nope", CancellationToken.None));
        var archived = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "old-plan", CancellationToken.None));
        var card = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "card-plan", CancellationToken.None));

        Assert.AreEqual(400, unknown.StatusCode);
        Assert.AreEqual(400, archived.StatusCode);
        Assert.AreEqual(422, card.StatusCode);
    }

    [TestMethod]
    public async Task ProviderRefusalSurfacesAs422WithItsReason()
    {
        var fake = FakeMaxio.WithCatalog();
        fake.Intercept = (request, _) => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? FakeMaxio.Json(422, new System.Text.Json.Nodes.JsonObject { ["errors"] = new System.Text.Json.Nodes.JsonArray("Product is not available") })
            : null;

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            CreateService(fake).SubscribeAsync(Shopper, "basic-plan", CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.AreEqual("Product is not available", ex.Message);
    }

    [TestMethod]
    public async Task ProviderOutageSurfacesAsUnavailableWithoutLeakingDetails()
    {
        var fake = FakeMaxio.WithCatalog();
        fake.Intercept = (_, _) => throw new HttpRequestException("dns failure for maxio.test");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => CreateService(fake).GetPlansAsync(CancellationToken.None));

        Assert.AreEqual(503, ex.StatusCode);
        StringAssert.DoesNotMatch(ex.Message, new System.Text.RegularExpressions.Regex("maxio.test|dns"));
    }

    [TestMethod]
    public async Task SwitchMovesSubscriptionToNewPlanAndIsRepeatable()
    {
        var fake = FakeMaxio.WithCatalog();
        var customer = fake.AddCustomer(Shopper.Reference);
        var sub = fake.AddSubscription(customer, "eshop-pro");
        var service = CreateService(fake);

        var switched = await service.SwitchPlanAsync(Shopper, sub.Id, "basic-plan", CancellationToken.None);
        var again = await service.SwitchPlanAsync(Shopper, sub.Id, "basic-plan", CancellationToken.None);

        Assert.AreEqual("basic-plan", switched.PlanHandle);
        Assert.AreEqual("basic-plan", again.PlanHandle);
        Assert.AreEqual(1, fake.Count("PUT", $"/subscriptions/{sub.Id}.json"));
    }

    [TestMethod]
    public async Task SwitchOfCanceledSubscriptionIsAConflict()
    {
        var fake = FakeMaxio.WithCatalog();
        var customer = fake.AddCustomer(Shopper.Reference);
        var sub = fake.AddSubscription(customer, "eshop-pro", state: "canceled");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            CreateService(fake).SwitchPlanAsync(Shopper, sub.Id, "basic-plan", CancellationToken.None));

        Assert.AreEqual(409, ex.StatusCode);
        Assert.AreEqual(0, fake.Count("PUT", "/subscriptions/"));
    }

    [TestMethod]
    public async Task SwitchAndCancelRefuseSomeoneElsesSubscription()
    {
        var fake = FakeMaxio.WithCatalog();
        fake.AddCustomer(Shopper.Reference);
        var other = fake.AddCustomer("eshop-user-someone-else");
        var theirs = fake.AddSubscription(other, "eshop-pro");
        var service = CreateService(fake);

        var cancel = await Assert.ThrowsExceptionAsync<BillingException>(() => service.CancelAsync(Shopper, theirs.Id, CancellationToken.None));
        var change = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SwitchPlanAsync(Shopper, theirs.Id, "basic-plan", CancellationToken.None));

        Assert.AreEqual(404, cancel.StatusCode);
        Assert.AreEqual(404, change.StatusCode);
        Assert.AreEqual("active", theirs.State);
        Assert.AreEqual(0, fake.Count("DELETE", "/subscriptions/") + fake.Count("PUT", "/subscriptions/"));
    }

    [TestMethod]
    public async Task CancelIsImmediateAndRepeatable()
    {
        var fake = FakeMaxio.WithCatalog();
        var customer = fake.AddCustomer(Shopper.Reference);
        var sub = fake.AddSubscription(customer, "eshop-pro");
        var service = CreateService(fake);

        var canceled = await service.CancelAsync(Shopper, sub.Id, CancellationToken.None);
        var again = await service.CancelAsync(Shopper, sub.Id, CancellationToken.None);

        Assert.AreEqual("canceled", canceled.State);
        Assert.IsFalse(canceled.IsActive);
        Assert.IsNull(canceled.NextBillingAt);
        Assert.AreEqual("canceled", again.State);
        Assert.AreEqual(1, fake.Count("DELETE", $"/subscriptions/{sub.Id}.json"));
    }

    [TestMethod]
    public async Task CancelWhoseResponseIsLostIsSettledByReadingState()
    {
        var fake = FakeMaxio.WithCatalog();
        var customer = fake.AddCustomer(Shopper.Reference);
        var sub = fake.AddSubscription(customer, "eshop-pro");
        // The cancel lands, then the gateway answers 502; the SDK resends the DELETE, which Maxio refuses as already canceled.
        var deletes = 0;
        fake.AfterWrite = (request, _) => request.Method == HttpMethod.Delete && Interlocked.Increment(ref deletes) == 1
            ? FakeMaxio.Empty(502)
            : null;

        var result = await CreateService(fake).CancelAsync(Shopper, sub.Id, CancellationToken.None);

        Assert.AreEqual("canceled", result.State);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNothingForANewShopper()
    {
        var fake = FakeMaxio.WithCatalog();

        var list = await CreateService(fake).GetSubscriptionsAsync(Shopper, CancellationToken.None);

        Assert.AreEqual(0, list.Subscriptions.Count);
        Assert.AreEqual(0, fake.Count("POST", "/"));
    }
}
