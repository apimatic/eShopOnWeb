using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private static readonly BillingShopper Shopper = new("demouser@microsoft.com", "demouser@microsoft.com", "Demouser", "Shopper");

    private static MaxioSubscriptionBillingService ServiceOver(FakeMaxio fake)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(10),
            Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "test-api-key", BaseUrl = "https://maxio.test", ProductFamilyHandle = "test-family" });
        return new MaxioSubscriptionBillingService(client, new Converge(), settings, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    [TestMethod]
    public async Task GetPlans_ReturnsFamilyProducts_ByHandle()
    {
        var fake = new FakeMaxio();

        var catalog = await ServiceOver(fake).GetPlansAsync(CancellationToken.None);

        Assert.IsTrue(catalog.IsComplete);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29900, catalog.Plans.Single(p => p.Handle == "eshop-pro").PriceInCents);
        var request = fake.Requests.Single();
        Assert.AreEqual("maxio.test", request.Uri.Host, "Maxio:BaseUrl must override the subdomain-derived host");
        StringAssert.Contains(Uri.UnescapeDataString(request.Uri.AbsolutePath), "/product_families/handle:test-family/products.json");
    }

    [TestMethod]
    public async Task GetPlans_WhenWalkHitsPageCap_ReportsIncomplete()
    {
        var fake = new FakeMaxio { EndlessCatalog = true };

        var catalog = await ServiceOver(fake).GetPlansAsync(CancellationToken.None);

        Assert.IsFalse(catalog.IsComplete);
        Assert.AreEqual(MaxioSubscriptionBillingService.CatalogMaxPages, fake.Count(HttpMethod.Get, "/products.json"));
    }

    [TestMethod]
    public async Task Subscribe_ConcurrentRepeats_CreateExactlyOneCustomerAndSubscription()
    {
        var fake = new FakeMaxio { CreateDelay = TimeSpan.FromMilliseconds(150) };
        var service = ServiceOver(fake);

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None)));

        Assert.AreEqual(1, fake.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, fake.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, results.Select(r => r.SubscriptionId).Distinct().Count());
        Assert.AreEqual("active", results[0].State);
        Assert.AreEqual("eshop-pro", results[0].PlanHandle);
        Assert.AreEqual(29900, results[0].PriceInCents);
        Assert.IsNotNull(results[0].NextBillingAt);

        // A later repeat (another click, a new tab) finds it without writing again.
        var again = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);
        Assert.AreEqual(results[0].SubscriptionId, again.SubscriptionId);
        Assert.AreEqual(1, fake.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_SendsKeyAndInvoicedCollectionMethod()
    {
        var fake = new FakeMaxio();

        await ServiceOver(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        var customerBody = fake.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/customers.json")).Body!;
        StringAssert.Contains(customerBody, "\"reference\":\"demouser@microsoft.com\"");
        var subscriptionBody = fake.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")).Body!;
        StringAssert.Contains(subscriptionBody, "\"reference\":\"demouser@microsoft.com:eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task Subscribe_OnStatementsSite_UsesInvoiceCollection()
    {
        var fake = new FakeMaxio { RelationshipInvoicing = false };

        await ServiceOver(fake).SubscribeAsync(Shopper, "basic-plan", CancellationToken.None);

        var subscriptionBody = fake.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")).Body!;
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task Subscribe_CustomerCreatedElsewhere_ConvergesOnExistingCustomer()
    {
        var fake = new FakeMaxio { CustomerCreatedElsewhereBeforeCreate = true };

        var result = await ServiceOver(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(1, fake.Customers.Count);
        Assert.AreEqual("active", result.State);
    }

    [TestMethod]
    public async Task Subscribe_ConnectionDropsAfterProviderActed_ReturnsTheLandedSubscription()
    {
        var fake = new FakeMaxio { DropConnectionAfterSubscriptionCreate = true };

        var result = await ServiceOver(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(1, fake.Count(HttpMethod.Post, "/subscriptions.json"), "a POST must not be resent on a transport failure");
        Assert.AreEqual(1, fake.Subscriptions.Count);
        Assert.AreEqual((int)fake.Subscriptions.Values.Single()["id"]!, result.SubscriptionId);
    }

    [TestMethod]
    public async Task Subscribe_ProviderRejects_SurfacesRejectionWithProviderMessage()
    {
        var fake = new FakeMaxio { RejectSubscriptionWith = "Product is not available." };

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => ServiceOver(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(SubscriptionBillingErrorKind.Rejected, ex.Kind);
        Assert.AreEqual(422, ex.HttpStatusCode);
        StringAssert.Contains(ex.Message, "Product is not available.");
    }

    [TestMethod]
    public async Task Subscribe_PlanNotOffered_RefusedBeforeAnyWrite()
    {
        var fake = new FakeMaxio();

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => ServiceOver(fake).SubscribeAsync(Shopper, "not-in-family", CancellationToken.None));

        Assert.AreEqual(400, ex.HttpStatusCode);
        Assert.AreEqual(0, fake.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_PlanRequiringPaymentMethod_RefusedBeforeAnyWrite()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(FakeMaxio.Product(3, "card-plan", "Card Plan", 1000, requireCard: true));

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => ServiceOver(fake).SubscribeAsync(Shopper, "card-plan", CancellationToken.None));

        Assert.AreEqual(SubscriptionBillingErrorKind.Rejected, ex.Kind);
        Assert.AreEqual(0, fake.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_TruncatedCatalogWithoutThePlan_IsCatalogIncomplete()
    {
        var fake = new FakeMaxio { EndlessCatalog = true };

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => ServiceOver(fake).SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(SubscriptionBillingErrorKind.CatalogIncomplete, ex.Kind);
    }

    [TestMethod]
    public async Task ListSubscriptions_UnknownShopper_IsEmptyAndCreatesNothing()
    {
        var fake = new FakeMaxio();

        var list = await ServiceOver(fake).ListSubscriptionsAsync("nobody@example.com", CancellationToken.None);

        Assert.AreEqual(0, list.Count);
        Assert.AreEqual(0, fake.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ListSubscriptions_AfterSubscribe_ReturnsIt()
    {
        var fake = new FakeMaxio();
        var service = ServiceOver(fake);
        var created = await service.SubscribeAsync(Shopper, "basic-plan", CancellationToken.None);

        var list = await service.ListSubscriptionsAsync(Shopper.Reference, CancellationToken.None);

        Assert.AreEqual(created.SubscriptionId, list.Single().SubscriptionId);
        Assert.AreEqual("basic-plan", list.Single().PlanHandle);
    }

    [TestMethod]
    public void SettingsValidator_RefusesMissingValues_WithoutEchoingThem()
    {
        var validator = new MaxioSettingsValidator();

        var missing = validator.Validate(null, new MaxioSettings());
        Assert.IsTrue(missing.Failed);
        StringAssert.Contains(missing.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(missing.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(missing.FailureMessage, "Maxio:ProductFamilyHandle");

        var blankKey = validator.Validate(null, new MaxioSettings { ApiKey = "  ", Subdomain = "s", ProductFamilyHandle = "f" });
        Assert.IsTrue(blankKey.Failed);

        var viaBaseUrl = validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://proxy.example", ProductFamilyHandle = "f" });
        Assert.IsTrue(viaBaseUrl.Succeeded, "BaseUrl stands in for Subdomain");

        var badBaseUrl = validator.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "not a url", ProductFamilyHandle = "f" });
        Assert.IsTrue(badBaseUrl.Failed);
    }
}
