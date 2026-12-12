using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private const string User = "Shopper@Example.com";

    private static (MaxioSubscriptionBillingService Service, FakeMaxio Fake) Create(FakeMaxio? fake = null)
    {
        fake ??= new FakeMaxio().WithDefaultCatalog();
        return (CreateService(fake, FakeMaxio.FamilyHandle), fake);
    }

    private static MaxioSubscriptionBillingService CreateService(FakeMaxio fake, string familyHandle)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            BaseUrl = "https://maxio.test",
            ProductFamilyHandle = familyHandle,
            PlanCatalogCacheDuration = TimeSpan.Zero,
        };
        // The production configuration path, including the verbatim Maxio:BaseUrl override.
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, settings);
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return new MaxioSubscriptionBillingService(client, new KeyedConverger(NullLogger<KeyedConverger>.Instance),
            new MemoryCache(new MemoryCacheOptions()), Options.Create(settings), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    [TestMethod]
    public async Task ListsOnlyNonArchivedPlansOfTheFamily()
    {
        var (service, _) = Create();

        var catalog = await service.GetPlansAsync(CancellationToken.None);

        Assert.IsTrue(catalog.IsComplete);
        CollectionAssert.AreEquivalent(new[] { "pro", "basic", "card-only" }, catalog.Plans.Select(p => p.Handle).ToArray());
        var pro = catalog.Plans.Single(p => p.Handle == "pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task ReportsATruncatedCatalogAndRefusesToSubscribeToAPlanItCannotVerify()
    {
        var fake = new FakeMaxio();
        for (var i = 0; i < MaxioSubscriptionBillingService.PageSize * MaxioSubscriptionBillingService.MaxPages + 1; i++)
            fake.Products.Add(FakeMaxio.Product(i + 1, $"plan-{i}", $"Plan {i}", 100));
        var (service, _) = Create(fake);

        var catalog = await service.GetPlansAsync(CancellationToken.None);
        Assert.IsFalse(catalog.IsComplete);
        Assert.AreEqual(MaxioSubscriptionBillingService.PageSize * MaxioSubscriptionBillingService.MaxPages, catalog.Plans.Count);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(User, $"plan-{catalog.Plans.Count}"));
        Assert.AreEqual(BillingErrorKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(0, fake.CountRequests("POST /customers.json"));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionWithKeysAndInvoiceCollection()
    {
        var (service, fake) = Create();

        var result = await service.SubscribeAsync(User, "pro");

        Assert.IsTrue(result.Created);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.AreEqual("pro", result.Subscription.PlanHandle);
        Assert.AreEqual(29900, result.Subscription.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T12:00:00-05:00"), result.Subscription.NextBillingAt);
        Assert.AreEqual(1, fake.CountRequests("POST /customers.json"));
        Assert.AreEqual(1, fake.CountRequests("POST /subscriptions.json"));
        Assert.IsTrue(fake.CustomersByReference.ContainsKey("shopper@example.com"), "customer reference is the normalized user name");
        var subscriptionBody = JsonNode.Parse(fake.PostBodies.Last())!["subscription"]!;
        Assert.AreEqual(MaxioSubscriptionBillingService.SubscriptionReference("shopper@example.com", FakeMaxio.FamilyHandle),
            subscriptionBody["reference"]!.GetValue<string>());
        Assert.AreEqual("remittance", subscriptionBody["payment_collection_method"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task UsesInvoiceCollectionOnStatementBasedSites()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.RelationshipInvoicing = false;
        var (service, _) = Create(fake);

        await service.SubscribeAsync(User, "pro");

        Assert.AreEqual("invoice", JsonNode.Parse(fake.PostBodies.Last())!["subscription"]!["payment_collection_method"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task RepeatReturnsTheExistingSubscriptionWithoutWriting()
    {
        var (service, fake) = Create();
        var first = await service.SubscribeAsync(User, "pro");

        var again = await service.SubscribeAsync(User.ToUpperInvariant(), "pro");

        Assert.IsFalse(again.Created);
        Assert.AreEqual(first.Subscription.Id, again.Subscription.Id);
        Assert.AreEqual(1, fake.CountRequests("POST /customers.json"));
        Assert.AreEqual(1, fake.CountRequests("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task ConcurrentRepeatsMakeOneProviderWriteAndAllSucceed()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.SubscriptionCreateDelay = TimeSpan.FromMilliseconds(200);
        var (service, _) = Create(fake);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => service.SubscribeAsync(User, "pro"))));

        Assert.AreEqual(1, results.Select(r => r.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, results.Count(r => r.Created));
        Assert.AreEqual(1, fake.CountRequests("POST /customers.json"));
        Assert.AreEqual(1, fake.CountRequests("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterTheProviderActedIsSettledByLookingTheKeyUp()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.NextSubscriptionCreateFault = FakeMaxio.CreateFault.StoreThenDropConnection;
        var (service, _) = Create(fake);

        var result = await service.SubscribeAsync(User, "pro");

        Assert.AreEqual("pro", result.Subscription.PlanHandle);
        Assert.AreEqual(1, fake.Subscriptions.Count);
        Assert.AreEqual(1, fake.CountRequests("POST /subscriptions.json"), "a POST must not be resent on a transport failure");
    }

    [TestMethod]
    public async Task RefusalForAKeyTheProviderAlreadyHoldsIsAnsweredWithTheRecord()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.NextSubscriptionCreateFault = FakeMaxio.CreateFault.StoreThenReject422;
        var (service, _) = Create(fake);

        var result = await service.SubscribeAsync(User, "pro");

        Assert.AreEqual(fake.Subscriptions.Single()["id"]!.GetValue<int>(), result.Subscription.Id);
    }

    [TestMethod]
    public async Task GenuineRefusalSurfacesTheProviderErrors()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.NextSubscriptionCreateFault = FakeMaxio.CreateFault.Reject422;
        var (service, _) = Create(fake);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(User, "pro"));

        Assert.AreEqual(BillingErrorKind.ProviderRejected, ex.Kind);
        Assert.AreEqual(422, ex.ProviderStatus);
        StringAssert.Contains(ex.ProviderErrors.Single(), "No payment method");
        Assert.AreEqual(0, fake.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ExistingCustomerIsReusedNotRecreated()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.CustomersByReference["shopper@example.com"] = new JsonObject { ["id"] = 42, ["reference"] = "shopper@example.com" };
        var (service, _) = Create(fake);

        await service.SubscribeAsync(User, "basic");

        Assert.AreEqual(0, fake.CountRequests("POST /customers.json"));
        Assert.AreEqual(42, fake.Subscriptions.Single()["customer"]!["id"]!.GetValue<int>());
    }

    [TestMethod]
    public async Task RejectsPlansOutsideTheFamilyArchivedOrRequiringACard()
    {
        var (service, fake) = Create();

        foreach (var handle in new[] { "nope", "old", "card-only", "" })
        {
            var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(User, handle));
            Assert.AreEqual(BillingErrorKind.InvalidRequest, ex.Kind, handle);
        }
        Assert.AreEqual(0, fake.CountRequests("POST /customers.json"));
        Assert.AreEqual(0, fake.CountRequests("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task ADifferentPlanInTheSameFamilyIsAConflict()
    {
        var (service, fake) = Create();
        await service.SubscribeAsync(User, "pro");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(User, "basic"));

        Assert.AreEqual(BillingErrorKind.Conflict, ex.Kind);
        Assert.AreEqual(1, fake.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewUserAndCreatesNothing()
    {
        var (service, fake) = Create();

        var list = await service.GetSubscriptionsAsync(User, CancellationToken.None);

        Assert.AreEqual(0, list.Subscriptions.Count);
        Assert.IsTrue(list.IsComplete);
        Assert.AreEqual(0, fake.CountRequests("POST /customers.json"));
    }

    [TestMethod]
    public async Task MySubscriptionsShowsOnlyTheCallersRows()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        fake.ForeignListRows.Add(new JsonObject { ["id"] = 9, ["state"] = "active", ["customer"] = new JsonObject { ["id"] = 999999 } });
        var (service, _) = Create(fake);
        var mine = await service.SubscribeAsync(User, "pro");

        var list = await service.GetSubscriptionsAsync(User, CancellationToken.None);

        Assert.AreEqual(mine.Subscription.Id, list.Subscriptions.Single().Id);
        Assert.AreEqual("pro", list.Subscriptions.Single().PlanHandle);
    }

    [TestMethod]
    public async Task MissingProductFamilyIsAProviderSideFailure()
    {
        var service = CreateService(new FakeMaxio(), "missing");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.GetPlansAsync(CancellationToken.None));

        Assert.AreEqual(BillingErrorKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(404, ex.ProviderStatus);
    }

    [TestMethod]
    public void SettingsValidatorRequiresKeyFamilyAndAHost()
    {
        var validator = new MaxioSettingsValidator();
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://h", ProductFamilyHandle = "f" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "not a url", ProductFamilyHandle = "f" }).Failed);
    }

    [TestMethod]
    public void SubscriptionReferenceIsDeterministicPerUserAndFamily()
    {
        var a = MaxioSubscriptionBillingService.SubscriptionReference("a@x.com", "fam");
        Assert.AreEqual(a, MaxioSubscriptionBillingService.SubscriptionReference("a@x.com", "fam"));
        Assert.AreNotEqual(a, MaxioSubscriptionBillingService.SubscriptionReference("b@x.com", "fam"));
        Assert.AreNotEqual(a, MaxioSubscriptionBillingService.SubscriptionReference("a@x.com", "other"));
    }
}
