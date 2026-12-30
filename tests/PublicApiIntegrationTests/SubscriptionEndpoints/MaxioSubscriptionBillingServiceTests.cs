using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PublicApiIntegrationTests.SubscriptionEndpoints.MaxioStub;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private const string Family = "eshop-subscribe";
    private const string Reference = "eshop:shopper@example.com";
    private const string Plans = "GET /product_families/handle%3Aeshop-subscribe/products.json";
    private const string Lookup = "GET /customers/lookup.json";
    private const string CreateCustomer = "POST /customers.json";
    private const string ListSubs = "GET /customers/42/subscriptions.json";
    private const string ReadSite = "GET /site.json";
    private const string CreateSub = "POST /subscriptions.json";
    private const string Migrate = "POST /subscriptions/7/migrations.json";
    private const string Cancel = "DELETE /subscriptions/7.json";

    private static readonly BillingCustomer Shopper = new(Reference, "shopper@example.com", "shopper", "Shopper");

    private static (MaxioSubscriptionBillingService Service, MaxioStub Stub) Create(Action<MaxioStub> routes)
    {
        var stub = new MaxioStub()
            .On(Plans, HttpStatusCode.OK, Products(Product("eshop-pro", 29900), Product("basic-plan", 2900), Product("card-plan", 100, requireCard: true)))
            .On(Lookup, HttpStatusCode.OK, Customer(42, Reference))
            .On(ReadSite, HttpStatusCode.OK, Site(relationshipInvoicing: false));
        routes(stub);

        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Retry = new RetryOptions { Delay = TimeSpan.FromMilliseconds(1), MaxJitter = TimeSpan.Zero },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);

        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = Family,
            CallBudgetSeconds = 10,
        });
        var service = new MaxioSubscriptionBillingService(client, settings, new KeyedTurns(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioSubscriptionBillingService>.Instance);
        return (service, stub);
    }

    [TestMethod]
    public async Task Subscribe_WhenALiveSubscriptionToThePlanExists_ReturnsItAndSendsNothing()
    {
        var (service, stub) = Create(s => s.On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(7, "eshop-pro", "active"))));

        var change = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.IsFalse(change.Changed);
        Assert.AreEqual(7, change.Subscription.Id);
        Assert.AreEqual(0, stub.Count(CreateSub));
        Assert.AreEqual(0, stub.Count(CreateCustomer));
    }

    [TestMethod]
    public async Task Subscribe_ForANewShopper_CreatesTheCustomerThenTheSubscriptionOnce()
    {
        var (service, stub) = Create(s => s
            .On(Lookup, HttpStatusCode.NotFound, "{}")
            .On(CreateCustomer, HttpStatusCode.Created, Customer(42, Reference))
            .On(ListSubs, HttpStatusCode.OK, "[]")
            .On(CreateSub, HttpStatusCode.Created, Subscription(7, "eshop-pro", "active")));

        var change = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.IsTrue(change.Changed);
        Assert.AreEqual("eshop-pro", change.Subscription.PlanHandle);
        Assert.IsTrue(change.Subscription.IsActive);
        Assert.IsNotNull(change.Subscription.NextBillingAt);
        Assert.AreEqual(1, stub.Count(CreateCustomer));
        Assert.AreEqual(1, stub.Count(CreateSub));
        StringAssert.Contains(stub.LastBody(CreateCustomer), "\"reference\":\"eshop:shopper@example.com\"");
        var body = stub.LastBody(CreateSub)!;
        StringAssert.Contains(body, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(body, "\"customer_id\":42");
        StringAssert.Contains(body, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task Subscribe_OnARelationshipInvoicingSite_UsesRemittance()
    {
        var (service, stub) = Create(s => s
            .On(ReadSite, HttpStatusCode.OK, Site(relationshipInvoicing: true))
            .On(ListSubs, HttpStatusCode.OK, "[]")
            .On(CreateSub, HttpStatusCode.Created, Subscription(7, "eshop-pro", "active")));

        await service.SubscribeAsync(Shopper, "eshop-pro");

        StringAssert.Contains(stub.LastBody(CreateSub), "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task Subscribe_WhenTheConnectionDropsAfterSending_ConfirmsByReadingAndDoesNotResend()
    {
        var listCalls = 0;
        var (service, stub) = Create(s => s
            .On(ListSubs, _ => Json(HttpStatusCode.OK, Interlocked.Increment(ref listCalls) == 1
                ? "[]"
                : Subscriptions(Subscription(7, "eshop-pro", "active"))))
            .On(CreateSub, _ => throw new HttpRequestException("connection reset")));

        var change = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.IsTrue(change.Changed);
        Assert.AreEqual(7, change.Subscription.Id);
        Assert.AreEqual(1, stub.Count(CreateSub));
    }

    [TestMethod]
    public async Task Subscribe_WhenTheConnectionDropsAndNothingWasCreated_ReportsAnUnknownOutcome()
    {
        var (service, stub) = Create(s => s
            .On(ListSubs, HttpStatusCode.OK, "[]")
            .On(CreateSub, _ => throw new HttpRequestException("connection reset")));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(BillingFailureKind.OutcomeUnknown, ex.Kind);
        Assert.AreEqual(1, stub.Count(CreateSub));
    }

    [TestMethod]
    public async Task Subscribe_WhenMaxioAnswers503_IsNotResent()
    {
        var (service, stub) = Create(s => s
            .On(ListSubs, HttpStatusCode.OK, "[]")
            .On(CreateSub, HttpStatusCode.ServiceUnavailable, "{\"errors\":[\"down\"]}"));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(BillingFailureKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(1, stub.Count(CreateSub));
    }

    [TestMethod]
    public async Task Subscribe_WhenMaxioRefuses_SurfacesItsErrors()
    {
        var (service, _) = Create(s => s
            .On(ListSubs, HttpStatusCode.OK, "[]")
            .On(CreateSub, HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"No payment method was on file\"]}"));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(BillingFailureKind.Rejected, ex.Kind);
        CollectionAssert.Contains(ex.Details.ToList(), "No payment method was on file");
    }

    [TestMethod]
    public async Task Subscribe_ToAPlanTheFamilyDoesNotOffer_IsInvalidAndSendsNoWrite()
    {
        var (service, stub) = Create(_ => { });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "not-offered"));

        Assert.AreEqual(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.AreEqual(0, stub.Count(CreateSub));
        Assert.AreEqual(0, stub.Count(Lookup));
    }

    [TestMethod]
    public async Task Subscribe_ToAPlanThatRequiresACard_IsRejected()
    {
        var (service, stub) = Create(_ => { });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "card-plan"));

        Assert.AreEqual(BillingFailureKind.Rejected, ex.Kind);
        Assert.AreEqual(0, stub.Count(CreateSub));
    }

    [TestMethod]
    public async Task Lookup401_IsAConfigurationFailure_AndNeverCreatesACustomer()
    {
        var (service, stub) = Create(s => s.On(Lookup, HttpStatusCode.Unauthorized, "{}"));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SubscribeAsync(Shopper, "eshop-pro"));

        Assert.AreEqual(BillingFailureKind.Configuration, ex.Kind);
        Assert.AreEqual(0, stub.Count(CreateCustomer));
    }

    [TestMethod]
    public async Task ListSubscriptions_ForAShopperWithoutACustomer_IsEmptyAndCreatesNothing()
    {
        var (service, stub) = Create(s => s.On(Lookup, HttpStatusCode.NotFound, "{}"));

        var subscriptions = await service.ListSubscriptionsAsync(Shopper);

        Assert.AreEqual(0, subscriptions.Count);
        Assert.AreEqual(0, stub.Count(CreateCustomer));
    }

    [TestMethod]
    public async Task Switch_SendsTheNewHandleWithPreservedPeriod_Once()
    {
        var (service, stub) = Create(s => s
            .On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(7, "eshop-pro", "active")))
            .On(Migrate, HttpStatusCode.OK, Subscription(7, "basic-plan", "active", 2900)));

        var change = await service.SwitchPlanAsync(Shopper, 7, "basic-plan");

        Assert.IsTrue(change.Changed);
        Assert.AreEqual("basic-plan", change.Subscription.PlanHandle);
        Assert.AreEqual(1, stub.Count(Migrate));
        StringAssert.Contains(stub.LastBody(Migrate), "\"product_handle\":\"basic-plan\"");
        StringAssert.Contains(stub.LastBody(Migrate), "\"preserve_period\":true");
    }

    [TestMethod]
    public async Task Switch_WhenAlreadyOnThePlan_SendsNothing()
    {
        var (service, stub) = Create(s => s.On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(7, "basic-plan", "active"))));

        var change = await service.SwitchPlanAsync(Shopper, 7, "basic-plan");

        Assert.IsFalse(change.Changed);
        Assert.AreEqual(0, stub.Count(Migrate));
    }

    [TestMethod]
    public async Task Switch_ASubscriptionTheShopperDoesNotOwn_IsNotFound()
    {
        var (service, stub) = Create(s => s.On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(8, "eshop-pro", "active"))));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.SwitchPlanAsync(Shopper, 7, "basic-plan"));

        Assert.AreEqual(BillingFailureKind.NotFound, ex.Kind);
        Assert.AreEqual(0, stub.Count(Migrate));
    }

    [TestMethod]
    public async Task Cancel_WhenAlreadyCanceled_SendsNothing()
    {
        var (service, stub) = Create(s => s.On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(7, "eshop-pro", "canceled"))));

        var change = await service.CancelAsync(Shopper, 7);

        Assert.IsFalse(change.Changed);
        Assert.IsFalse(change.Subscription.IsActive);
        Assert.AreEqual(0, stub.Count(Cancel));
    }

    [TestMethod]
    public async Task Cancel_CancelsImmediately()
    {
        var (service, stub) = Create(s => s
            .On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(7, "eshop-pro", "active")))
            .On(Cancel, HttpStatusCode.OK, Subscription(7, "eshop-pro", "canceled")));

        var change = await service.CancelAsync(Shopper, 7);

        Assert.IsTrue(change.Changed);
        Assert.AreEqual("canceled", change.Subscription.State);
        Assert.IsNull(change.Subscription.NextBillingAt);
        Assert.IsFalse(stub.LastBody(Cancel)!.Contains("cancel_at_end_of_period"));
    }

    [TestMethod]
    public async Task Cancel_WhenMaxioAnswers500_IsNotResent()
    {
        var (service, stub) = Create(s => s
            .On(ListSubs, HttpStatusCode.OK, Subscriptions(Subscription(7, "eshop-pro", "active")))
            .On(Cancel, HttpStatusCode.InternalServerError, "{}"));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.CancelAsync(Shopper, 7));

        Assert.AreEqual(BillingFailureKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(1, stub.Count(Cancel));
    }

    [TestMethod]
    public async Task ListPlans_StoppedByThePageCap_IsReportedAsTruncated()
    {
        var fullPage = Products(Enumerable.Range(0, MaxioSubscriptionBillingService.PlansPerPage)
            .Select(i => Product($"plan-{i}", 100)).ToArray());
        var (service, stub) = Create(s => s.On(Plans, HttpStatusCode.OK, fullPage));

        var catalog = await service.ListPlansAsync();

        Assert.IsTrue(catalog.Truncated);
        Assert.AreEqual(MaxioSubscriptionBillingService.MaxPlanPages, stub.Count(Plans));
    }

    [TestMethod]
    public async Task ListPlans_ExcludesNothingOfferedAndSendsTheFamilyHandle()
    {
        var (service, stub) = Create(_ => { });

        var catalog = await service.ListPlansAsync();

        Assert.IsFalse(catalog.Truncated);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan", "card-plan" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(1, stub.Count(Plans));
    }
}
