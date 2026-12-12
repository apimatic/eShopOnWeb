using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTest
{
    private static readonly BillingUser Demo = new("demouser@microsoft.com", "demouser@microsoft.com");

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        var maxio = new FakeMaxio();
        maxio.Products.Add(("card-only", "Card Only", 500, true)); // needs card capture — not offered

        var catalog = await maxio.CreateService().GetPlansAsync(CancellationToken.None);

        Assert.IsTrue(catalog.IsComplete);
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29900, catalog.Plans.Single(p => p.Handle == "eshop-pro").PriceInCents);
    }

    [TestMethod]
    public async Task PlanListingStopsAtThePageCapAndSaysSo()
    {
        var maxio = new FakeMaxio { EndlessProductPages = true };

        var catalog = await maxio.CreateService().GetPlansAsync(CancellationToken.None);

        Assert.IsFalse(catalog.IsComplete);
        Assert.AreEqual(MaxioSubscriptionBillingService.MaxPlanPages, maxio.ProductPageReads);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce()
    {
        var maxio = new FakeMaxio();

        var result = await maxio.CreateService().SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual(29900, result.Subscription.PriceInCents);
        Assert.IsNotNull(result.Subscription.NextBillingAt);
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);

        var sent = JsonNode.Parse(maxio.SubscriptionPostBodies.Single())!["subscription"]!;
        Assert.AreEqual("eshop-pro", (string?)sent["product_handle"]);
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"]);
        Assert.AreEqual(BillingReferences.SubscriptionReference(BillingReferences.CustomerReference(Demo.UserName), "eshop-pro"),
            (string?)sent["reference"]);
    }

    [TestMethod]
    public async Task StatementBasedSitesAreInvoiced()
    {
        var maxio = new FakeMaxio { RelationshipInvoicing = false };

        await maxio.CreateService().SubscribeAsync(Demo, "basic-plan", CancellationToken.None);

        var sent = JsonNode.Parse(maxio.SubscriptionPostBodies.Single())!["subscription"]!;
        Assert.AreEqual("invoice", (string?)sent["payment_collection_method"]);
    }

    [TestMethod]
    public async Task UnknownSiteArchitectureFailsClosedWithoutAWrite()
    {
        var maxio = new FakeMaxio { RelationshipInvoicing = null };

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => maxio.CreateService().SubscribeAsync(Demo, "basic-plan", CancellationToken.None));

        Assert.AreEqual(BillingFailure.ProviderUnavailable, ex.Failure);
        Assert.AreEqual(0, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RepeatReturnsTheExistingSubscription()
    {
        var maxio = new FakeMaxio();
        var service = maxio.CreateService();

        var first = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);
        // A fresh service instance stands in for a restarted app: nothing local survives, Maxio's record does.
        var again = await maxio.CreateService().SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(first.Created);
        Assert.IsFalse(again.Created);
        Assert.AreEqual(first.Subscription.Id, again.Subscription.Id);
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesConvergeOnOneRecord()
    {
        var maxio = new FakeMaxio();
        var service = maxio.CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.SubscribeAsync(Demo, "basic-plan", CancellationToken.None)));

        Assert.AreEqual(1, results.Select(r => r.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, results.Count(r => r.Created));
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsReportedAsSuccess()
    {
        var maxio = new FakeMaxio { DropSubscriptionPostsAfterLanding = 1 };

        var result = await maxio.CreateService().SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(1, maxio.SubscriptionPosts); // the SDK does not resend the POST; we re-found it instead
        Assert.AreEqual(maxio.Subscriptions.Values.Single()["id"]!.GetValue<int>(), result.Subscription.Id);
    }

    [TestMethod]
    public async Task ProviderRefusalWithNoRecordSurfacesAsRejected()
    {
        var maxio = new FakeMaxio { RejectSubscriptionsWith = "No payment method was on file for the $299.00 balance" };

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => maxio.CreateService().SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailure.Rejected, ex.Failure);
        Assert.AreEqual(422, ex.HttpStatus);
        StringAssert.Contains(ex.Message, "No payment method");
    }

    [TestMethod]
    public async Task PlanNotInTheFamilyIsRefusedBeforeAnyWrite()
    {
        var maxio = new FakeMaxio();

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => maxio.CreateService().SubscribeAsync(Demo, "api-call", CancellationToken.None));

        Assert.AreEqual(BillingFailure.InvalidRequest, ex.Failure);
        Assert.AreEqual(0, maxio.CustomerPosts);
        Assert.AreEqual(0, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnverifiablePlanOnATruncatedListIsRetryableNotInvalid()
    {
        var maxio = new FakeMaxio { EndlessProductPages = true };

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => maxio.CreateService().SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailure.TemporarilyUnavailable, ex.Failure);
        Assert.AreEqual(0, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewUserAndCreatesNothing()
    {
        var maxio = new FakeMaxio();

        var list = await maxio.CreateService().GetSubscriptionsAsync("nobody@microsoft.com", CancellationToken.None);

        Assert.AreEqual(0, list.Count);
        Assert.AreEqual(0, maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task MySubscriptionsListsWhatMaxioHolds()
    {
        var maxio = new FakeMaxio();
        var service = maxio.CreateService();
        await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);
        await service.SubscribeAsync(Demo, "basic-plan", CancellationToken.None);

        var list = await maxio.CreateService().GetSubscriptionsAsync(Demo.UserName.ToUpperInvariant(), CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, list.Select(s => s.PlanHandle).ToArray());
    }

    [TestMethod]
    public void ReferencesAreDeterministicAndCarryNoEmail()
    {
        var a = BillingReferences.CustomerReference("demouser@microsoft.com");
        Assert.AreEqual(a, BillingReferences.CustomerReference(" DemoUser@Microsoft.com "));
        Assert.IsFalse(a.Contains("demouser"));
        Assert.AreNotEqual(
            BillingReferences.SubscriptionReference(a, "eshop-pro"),
            BillingReferences.SubscriptionReference(a, "basic-plan"));
    }

    [TestMethod]
    public void SettingsValidatorRejectsMissingValuesWithoutEchoingThem()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "", ProductFamilyHandle = null });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }
}
