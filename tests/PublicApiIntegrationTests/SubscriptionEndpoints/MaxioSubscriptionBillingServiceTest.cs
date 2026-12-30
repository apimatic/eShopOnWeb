using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTest
{
    private static readonly BillingCustomer Shopper = new("shopper@example.com", "shopper@example.com", "shopper@example.com");
    private static readonly BillingCustomer OtherShopper = new("other@example.com", "other@example.com", "other@example.com");

    private static (MaxioSubscriptionBillingService Service, FakeMaxio Maxio) Create()
    {
        var fake = new FakeMaxio();
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = "https://maxio.test",
        };
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioBillingServiceCollectionExtensions.ConfigureClient(options, settings);
        options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance };
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake), options);
        var service = new MaxioSubscriptionBillingService(client, Options.Create(settings), new KeyedTurns(),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
        return (service, fake);
    }

    [TestMethod]
    public async Task ListPlansReturnsUnarchivedProductsOfTheConfiguredFamily()
    {
        var (service, maxio) = Create();

        var catalog = await service.ListPlansAsync();

        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(catalog.IsTruncated);
        Assert.AreEqual(29900, catalog.Plans.Single(p => p.Handle == "eshop-pro").PriceInCents);
        var request = maxio.Requests.Single();
        Assert.AreEqual("/product_families/handle:eshop-subscribe/products.json", System.Uri.UnescapeDataString(request.Path));
        StringAssert.Contains(request.Query, "per_page=200");
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce()
    {
        var (service, maxio) = Create();

        var result = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.AreEqual(BillingWriteOutcome.Performed, result.Outcome);
        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.IsTrue(result.Subscription.IsActive);
        Assert.AreEqual(29900, result.Subscription.PriceInCents);
        Assert.IsNotNull(result.Subscription.NextBillingAt);
        Assert.AreEqual(1, maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));

        var customerBody = JsonNode.Parse(maxio.Requests.Single(r => r.Path == "/customers.json").Body!)!["customer"]!;
        Assert.AreEqual("shopper@example.com", customerBody["reference"]!.GetValue<string>());
        var subscriptionBody = JsonNode.Parse(maxio.Requests.Single(r => r.Path == "/subscriptions.json").Body!)!["subscription"]!;
        Assert.AreEqual("eshop-pro", subscriptionBody["product_handle"]!.GetValue<string>());
        Assert.AreEqual(maxio.Customers["shopper@example.com"], subscriptionBody["customer_id"]!.GetValue<int>());
        Assert.AreEqual("remittance", subscriptionBody["payment_collection_method"]!.GetValue<string>());
        Assert.AreEqual("remittance", result.Subscription.PaymentCollectionMethod);
    }

    [TestMethod]
    public async Task StatementsSiteSubscribesWithInvoiceCollection()
    {
        var (service, maxio) = Create();
        maxio.RelationshipInvoicing = false;

        var result = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.AreEqual("invoice", maxio.CollectionMethods[result.Subscription.Id]);
    }

    [TestMethod]
    public async Task UnknownSiteArchitectureIsNotGuessed()
    {
        var (service, maxio) = Create();
        maxio.RelationshipInvoicing = null;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(SubscriptionBillingErrorKind.ProviderFailure, ex.Kind);
        Assert.AreEqual(0, maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SiteIsReadOncePerProcess()
    {
        var (service, maxio) = Create();

        await service.SubscribeAsync(Shopper, "eshop-pro");
        await service.SubscribeAsync(OtherShopper, "basic-plan");

        Assert.AreEqual(1, maxio.Count("GET", "/site.json"));
    }

    [TestMethod]
    public async Task SubscribeAgainReturnsTheExistingSubscriptionWithoutWriting()
    {
        var (service, maxio) = Create();
        var first = await service.SubscribeAsync(Shopper, "eshop-pro");

        var second = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.AreEqual(BillingWriteOutcome.AlreadyInEffect, second.Outcome);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubscribeCreatesOneCustomerAndOneSubscription()
    {
        var (service, maxio) = Create();
        maxio.WriteDelay = System.TimeSpan.FromMilliseconds(300);

        var results = await Task.WhenAll(
            service.SubscribeAsync(Shopper, "eshop-pro"),
            service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(1, maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));
        Assert.AreEqual(results[0].Subscription.Id, results[1].Subscription.Id);
        Assert.AreEqual(1, maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscribeAfterCancelCreatesANewSubscription()
    {
        var (service, maxio) = Create();
        var first = await service.SubscribeAsync(Shopper, "eshop-pro");
        await service.CancelAsync(Shopper, first.Subscription.Id);

        var again = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.AreEqual(BillingWriteOutcome.Performed, again.Outcome);
        Assert.AreNotEqual(first.Subscription.Id, again.Subscription.Id);
        Assert.AreEqual(1, maxio.Count("POST", "/customers.json"));
    }

    [TestMethod]
    public async Task SubscribeReusesAnExistingCustomer()
    {
        var (service, maxio) = Create();
        var customerId = maxio.AddCustomer("shopper@example.com");

        var result = await service.SubscribeAsync(Shopper, "basic-plan");

        Assert.AreEqual(0, maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(customerId, maxio.Subscriptions[result.Subscription.Id].CustomerId);
    }

    [TestMethod]
    public async Task SubscribeToAPlanThatIsNotOfferedIsRejectedBeforeAnyWrite()
    {
        var (service, maxio) = Create();

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "old-plan"));

        Assert.AreEqual(SubscriptionBillingErrorKind.InvalidRequest, ex.Kind);
        Assert.AreEqual(0, maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterCreateIsConfirmedByARead()
    {
        var (service, maxio) = Create();
        maxio.Failures["POST /subscriptions.json"] = FakeMaxio.Failure.ActThenDrop;

        var result = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.AreEqual(BillingWriteOutcome.ConfirmedAfterUnknownOutcome, result.Outcome);
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"), "the write must never be resent");
        Assert.AreEqual(1, maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task DroppedConnectionWithNoTraceIsReportedAsUnknownOutcome()
    {
        var (service, maxio) = Create();
        maxio.Failures["POST /subscriptions.json"] = FakeMaxio.Failure.DropWithoutActing;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(SubscriptionBillingErrorKind.OutcomeUnknown, ex.Kind);
        Assert.AreEqual(503, ex.HttpStatusCode);
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ProviderRejectionStandsAndIsNotResent()
    {
        var (service, maxio) = Create();
        maxio.Failures["POST /subscriptions.json"] = FakeMaxio.Failure.Reject422;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(SubscriptionBillingErrorKind.Rejected, ex.Kind);
        CollectionAssert.Contains(ex.ProviderErrors.ToList(), "Rejected by fake Maxio");
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ProviderUnavailableOnAWriteIsNotRetried()
    {
        var (service, maxio) = Create();
        maxio.Failures["POST /subscriptions.json"] = FakeMaxio.Failure.Unavailable503;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(SubscriptionBillingErrorKind.ProviderFailure, ex.Kind);
        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task RejectedCredentialsAreAProviderFailureNotTheCallersFault()
    {
        var (service, maxio) = Create();
        maxio.Failures["POST /customers.json"] = FakeMaxio.Failure.Unauthorized401;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(502, ex.HttpStatusCode);
    }

    [TestMethod]
    public async Task ListSubscriptionsForAShopperWithoutCustomerIsEmptyAndCreatesNothing()
    {
        var (service, maxio) = Create();

        var list = await service.ListSubscriptionsAsync(Shopper);

        Assert.AreEqual(0, list.Count);
        Assert.AreEqual(0, maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanImmediately()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(Shopper, "eshop-pro");

        var result = await service.SwitchPlanAsync(Shopper, sub.Subscription.Id, "basic-plan");

        Assert.AreEqual(BillingWriteOutcome.Performed, result.Outcome);
        Assert.AreEqual("basic-plan", result.Subscription.PlanHandle);
        Assert.AreEqual("basic-plan", maxio.Subscriptions[sub.Subscription.Id].ProductHandle);
        var put = maxio.Requests.Single(r => r.Method == HttpMethod.Put);
        var body = JsonNode.Parse(put.Body!)!["subscription"]!.AsObject();
        Assert.AreEqual("basic-plan", body["product_handle"]!.GetValue<string>());
        Assert.IsFalse(body.ContainsKey("product_change_delayed"), "a delayed change would not move the plan now");
        Assert.IsFalse(body.ContainsKey("defer_signup"));
    }

    [TestMethod]
    public async Task SwitchToTheCurrentPlanSendsNothing()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(Shopper, "eshop-pro");

        var result = await service.SwitchPlanAsync(Shopper, sub.Subscription.Id, "eshop-pro");

        Assert.AreEqual(BillingWriteOutcome.AlreadyInEffect, result.Outcome);
        Assert.AreEqual(0, maxio.Count("PUT", @"/subscriptions/\d+\.json"));
    }

    [TestMethod]
    public async Task SwitchOfAnotherShoppersSubscriptionIsNotFound()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(OtherShopper, "eshop-pro");
        await service.SubscribeAsync(Shopper, "basic-plan");

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SwitchPlanAsync(Shopper, sub.Subscription.Id, "basic-plan"));

        Assert.AreEqual(SubscriptionBillingErrorKind.NotFound, ex.Kind);
        Assert.AreEqual(0, maxio.Count("PUT", @"/subscriptions/\d+\.json"));
    }

    [TestMethod]
    public async Task SwitchWithDroppedConnectionIsConfirmedByARead()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(Shopper, "eshop-pro");
        maxio.Failures["PUT /subscriptions/{id}.json"] = FakeMaxio.Failure.ActThenDrop;

        var result = await service.SwitchPlanAsync(Shopper, sub.Subscription.Id, "basic-plan");

        Assert.AreEqual(BillingWriteOutcome.ConfirmedAfterUnknownOutcome, result.Outcome);
        Assert.AreEqual(1, maxio.Count("PUT", @"/subscriptions/\d+\.json"), "a PUT must not be resent by SDK retries");
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndIsIdempotent()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(Shopper, "eshop-pro");

        var first = await service.CancelAsync(Shopper, sub.Subscription.Id);
        var second = await service.CancelAsync(Shopper, sub.Subscription.Id);

        Assert.AreEqual(BillingWriteOutcome.Performed, first.Outcome);
        Assert.AreEqual("canceled", first.Subscription.State);
        Assert.IsFalse(first.Subscription.IsActive);
        Assert.AreEqual(BillingWriteOutcome.AlreadyInEffect, second.Outcome);
        Assert.AreEqual(1, maxio.Count("DELETE", @"/subscriptions/\d+\.json"));
    }

    [TestMethod]
    public async Task CancelWithServerErrorIsSentOnceAndReported()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(Shopper, "eshop-pro");
        maxio.Failures["DELETE /subscriptions/{id}.json"] = FakeMaxio.Failure.Unavailable503;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => service.CancelAsync(Shopper, sub.Subscription.Id));

        Assert.AreEqual(SubscriptionBillingErrorKind.ProviderFailure, ex.Kind);
        Assert.AreEqual(1, maxio.Count("DELETE", @"/subscriptions/\d+\.json"), "a DELETE must not be resent by SDK retries");
    }

    [TestMethod]
    public async Task SwitchOfACanceledSubscriptionIsAConflict()
    {
        var (service, maxio) = Create();
        var sub = await service.SubscribeAsync(Shopper, "eshop-pro");
        await service.CancelAsync(Shopper, sub.Subscription.Id);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SwitchPlanAsync(Shopper, sub.Subscription.Id, "basic-plan"));

        Assert.AreEqual(SubscriptionBillingErrorKind.Conflict, ex.Kind);
    }
}
