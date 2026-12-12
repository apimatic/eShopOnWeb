using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTest
{
    private static readonly Subscriber Demo = new("demouser@microsoft.com", "demouser@microsoft.com");

    private static MaxioSubscriptionBillingService ServiceOver(FakeMaxio fake)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "placeholder-not-a-real-key",
            ProductFamilyHandle = "test-family",
            BaseUrl = "https://maxio.example.test",
        };
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioBillingServiceCollectionExtensions.ConfigureClient(options, settings);
        options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance };
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, options);

        return new MaxioSubscriptionBillingService(
            client,
            new SubscriptionConverge(NullLogger<SubscriptionConverge>.Instance),
            Options.Create(settings),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    [TestMethod]
    public async Task ListsOfferedPlansWithoutArchivedOnes()
    {
        var catalog = await ServiceOver(new FakeMaxio()).ListPlansAsync();

        Assert.IsFalse(catalog.Truncated);
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, catalog.Plans.Select(p => p.Handle).ToArray());
        var pro = catalog.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task ReportsTruncationWhenTheCatalogExceedsThePageCap()
    {
        var fake = new FakeMaxio { ExtraProducts = MaxioSubscriptionBillingService.PlansPerPage * MaxioSubscriptionBillingService.MaxPlanPages };

        var catalog = await ServiceOver(fake).ListPlansAsync();

        Assert.IsTrue(catalog.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionKeyedByReference()
    {
        var fake = new FakeMaxio();

        var subscription = await ServiceOver(fake).SubscribeAsync(Demo, "eshop-pro");

        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(1, fake.CustomerPosts);
        Assert.AreEqual(1, fake.SubscriptionPosts);

        var sent = JsonNode.Parse(fake.SubscriptionBodies.Single())!["subscription"]!;
        var customerReference = MaxioReferences.ForCustomer(Demo.UserName);
        Assert.AreEqual(customerReference, (string?)sent["customer_reference"]);
        Assert.AreEqual(MaxioReferences.ForSubscription(customerReference, "eshop-pro"), (string?)sent["reference"]);
        Assert.AreEqual("eshop-pro", (string?)sent["product_handle"]);
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"]);
    }

    [TestMethod]
    public async Task UsesInvoiceCollectionOnLegacyStatementSites()
    {
        var fake = new FakeMaxio { RelationshipInvoicing = false };

        await ServiceOver(fake).SubscribeAsync(Demo, "basic-plan");

        var sent = JsonNode.Parse(fake.SubscriptionBodies.Single())!["subscription"]!;
        Assert.AreEqual("invoice", (string?)sent["payment_collection_method"]);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSubscribesConvergeOnOneRecord()
    {
        var fake = new FakeMaxio();
        var service = ServiceOver(fake);

        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.SubscribeAsync(Demo, "eshop-pro")));
        var later = await service.SubscribeAsync(Demo, "eshop-pro");
        // A fresh instance (a restart: no process state at all) still finds the provider's record.
        var afterRestart = await ServiceOver(fake).SubscribeAsync(Demo, "eshop-pro");

        Assert.AreEqual(1, concurrent.Append(later).Append(afterRestart).Select(s => s.Id).Distinct().Count());
        Assert.AreEqual(1, fake.CustomerPosts);
        Assert.AreEqual(1, fake.SubscriptionPosts);
        Assert.AreEqual(1, fake.SubscriptionCount);
    }

    [TestMethod]
    public async Task UserNameCaseDoesNotCreateASecondCustomer()
    {
        var fake = new FakeMaxio();
        var service = ServiceOver(fake);

        await service.SubscribeAsync(Demo, "eshop-pro");
        await service.SubscribeAsync(Demo with { UserName = "DemoUser@Microsoft.com" }, "eshop-pro");

        Assert.AreEqual(1, fake.CustomerCount);
        Assert.AreEqual(1, fake.SubscriptionCount);
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterTheProviderActedIsReportedAsSuccess()
    {
        var fake = new FakeMaxio
        {
            AfterSubscriptionStored = () => throw new HttpRequestException("connection reset"),
        };

        var subscription = await ServiceOver(fake).SubscribeAsync(Demo, "basic-plan");

        Assert.AreEqual("basic-plan", subscription.PlanHandle);
        Assert.AreEqual(1, fake.SubscriptionPosts, "a POST must not be resent on a transport failure");
        Assert.AreEqual(1, fake.SubscriptionCount);
    }

    [TestMethod]
    public async Task AProviderRefusalThatStandsIsReportedAsRejectedWithTheProviderMessage()
    {
        var fake = new FakeMaxio { RejectSubscriptionWith = "No payment method was on file for the $299.00 balance" };

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => ServiceOver(fake).SubscribeAsync(Demo, "eshop-pro"));

        Assert.AreEqual(SubscriptionBillingFailure.Rejected, ex.Failure);
        CollectionAssert.Contains(ex.ProviderErrors.ToList(), "No payment method was on file for the $299.00 balance");
        Assert.AreEqual(0, fake.SubscriptionCount);
    }

    [TestMethod]
    public async Task AnUnknownOrArchivedPlanIsRefusedBeforeAnyWrite()
    {
        var fake = new FakeMaxio();
        var service = ServiceOver(fake);

        var unknown = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Demo, "no-such-plan"));
        var archived = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Demo, "retired-plan"));

        Assert.AreEqual(SubscriptionBillingFailure.UnknownPlan, unknown.Failure);
        Assert.AreEqual(SubscriptionBillingFailure.UnknownPlan, archived.Failure);
        Assert.AreEqual(0, fake.CustomerPosts);
        Assert.AreEqual(0, fake.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ListingSubscriptionsForAShopperWhoNeverSubscribedCreatesNothing()
    {
        var fake = new FakeMaxio();

        var subscriptions = await ServiceOver(fake).ListSubscriptionsAsync("nobody@example.com");

        Assert.AreEqual(0, subscriptions.Count);
        Assert.AreEqual(0, fake.CustomerPosts);
    }

    [TestMethod]
    public async Task ListsOnlyTheCallersSubscriptions()
    {
        var fake = new FakeMaxio();
        var service = ServiceOver(fake);
        await service.SubscribeAsync(Demo, "eshop-pro");
        await service.SubscribeAsync(Demo, "basic-plan");
        await service.SubscribeAsync(new Subscriber("other@example.com", "other@example.com"), "basic-plan");

        var mine = await service.ListSubscriptionsAsync(Demo.UserName);

        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, mine.Select(s => s.PlanHandle).ToArray());
    }

    [TestMethod]
    public void ReferencesAreDeterministicAndDoNotContainTheEmail()
    {
        var a = MaxioReferences.ForCustomer("demouser@microsoft.com");
        var b = MaxioReferences.ForCustomer(" DEMOUSER@microsoft.com ");

        Assert.AreEqual(a, b);
        Assert.IsFalse(a.Contains("demouser", StringComparison.OrdinalIgnoreCase));
        Assert.AreNotEqual(a, MaxioReferences.ForCustomer("admin@microsoft.com"));
    }

    [TestMethod]
    public void SettingsValidationNamesEveryMissingKey()
    {
        var problems = new MaxioSettings().Validate();

        Assert.IsTrue(problems.Any(p => p.Contains("Maxio:ApiKey")));
        Assert.IsTrue(problems.Any(p => p.Contains("Maxio:ProductFamilyHandle")));
        Assert.IsTrue(problems.Any(p => p.Contains("Maxio:Subdomain")));
        Assert.AreEqual(0, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }.Validate().Count);
        Assert.AreEqual(0, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://proxy.example.test" }.Validate().Count);
        Assert.AreEqual(1, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://proxy.example.test" }.Validate().Count);
    }
}
