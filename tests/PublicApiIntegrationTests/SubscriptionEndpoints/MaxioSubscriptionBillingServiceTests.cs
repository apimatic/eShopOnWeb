using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private const string FamilyHandle = "eshop-subscribe";
    private const string Username = "demouser@microsoft.com";

    private const string FamilyListJson =
        """[{"product_family":{"id":3026731,"handle":"eshop-subscribe","name":"eShopSubscribe"}},{"product_family":{"id":999,"handle":"other-family","name":"Other"}}]""";

    private const string ProductsJson =
        """[{"product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}},{"product":{"id":7131000,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";

    private static (MaxioSubscriptionBillingService Service, StubMaxioHandler Handler) CreateService()
    {
        var handler = new StubMaxioHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test-site.chargify.com") };
        var client = new MaxioClient(http, Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = FamilyHandle
        }), NullLogger<MaxioClient>.Instance);

        var service = new MaxioSubscriptionBillingService(
            client,
            Options.Create(new MaxioOptions { ApiKey = "test-api-key", Subdomain = "test-site", ProductFamilyHandle = FamilyHandle }),
            new MemoryCache(new MemoryCacheOptions()),
            new MaxioUserLocks(),
            NullLogger<MaxioSubscriptionBillingService>.Instance);

        return (service, handler);
    }

    private static void RouteCatalog(StubMaxioHandler handler)
    {
        handler.On("GET /product_families.json", HttpStatusCode.OK, FamilyListJson);
        handler.On("GET /product_families/3026731/products.json", HttpStatusCode.OK, ProductsJson);
    }

    [TestMethod]
    public async Task GetPlans_ListsNonArchivedProductsOrderedByPrice()
    {
        var (service, handler) = CreateService();
        RouteCatalog(handler);

        var plans = await service.GetPlansAsync();

        Assert.AreEqual(2, plans.Count);
        Assert.AreEqual("basic-plan", plans[0].Handle); // $29.00 sorts before $299.00
        Assert.AreEqual("eshop-pro", plans[1].Handle);
        Assert.AreEqual(29900, plans[1].PriceInCents);
        // Family id resolved from the configured handle.
        Assert.IsTrue(handler.Requests.Any(r => r.Path == "/product_families/3026731/products.json"));
    }

    [TestMethod]
    public async Task Subscribe_CreatesCustomerWhenMissing_ThenSubscribes()
    {
        var (service, handler) = CreateService();
        RouteCatalog(handler);
        handler.On("GET /customers/lookup.json", HttpStatusCode.NotFound, "");
        handler.On("POST /customers.json", HttpStatusCode.Created,
            """{"customer":{"id":100429346,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
        handler.On("GET /customers/100429346/subscriptions.json", HttpStatusCode.OK, "[]");
        handler.On("POST /subscriptions.json", HttpStatusCode.Created,
            """{"subscription":{"id":95841995,"state":"active","reference":"eshop-demouser-microsoft-com-eshop-pro","next_assessment_at":"2027-01-22T15:04:23+05:00","product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}""");

        var outcome = await service.SubscribeAsync(new SubscribeRequest(Username, Username, "eshop-pro"));

        Assert.IsTrue(outcome.WasNewlyCreated);
        Assert.AreEqual(95841995, outcome.Subscription.Id);
        Assert.AreEqual("active", outcome.Subscription.State);

        var customerCreate = handler.Requests.Single(r => r.Method.Method == "POST" && r.Path == "/customers.json");
        StringAssert.Contains(customerCreate.Body!, "\"reference\":\"demouser@microsoft.com\"");

        var subCreate = handler.Requests.Single(r => r.Method.Method == "POST" && r.Path == "/subscriptions.json");
        StringAssert.Contains(subCreate.Body!, "\"customer_id\":100429346");
        StringAssert.Contains(subCreate.Body!, "\"product_id\":7130999");
        StringAssert.Contains(subCreate.Body!, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task Subscribe_ReturnsExistingSubscription_WhenAlreadySubscribedToPlan()
    {
        var (service, handler) = CreateService();
        RouteCatalog(handler);
        handler.On("GET /customers/lookup.json", HttpStatusCode.OK,
            """{"customer":{"id":100429346,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
        handler.On("GET /customers/100429346/subscriptions.json", HttpStatusCode.OK,
            """[{"subscription":{"id":95841995,"state":"active","product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}]""");

        var outcome = await service.SubscribeAsync(new SubscribeRequest(Username, Username, "eshop-pro"));

        Assert.IsFalse(outcome.WasNewlyCreated);
        Assert.AreEqual(95841995, outcome.Subscription.Id);
        // No customer creation and no subscription creation happened.
        Assert.IsFalse(handler.Requests.Any(r => r.Method.Method == "POST"));
    }

    [TestMethod]
    public async Task Subscribe_AllowsReSubscribe_AfterCancellation()
    {
        var (service, handler) = CreateService();
        RouteCatalog(handler);
        handler.On("GET /customers/lookup.json", HttpStatusCode.OK,
            """{"customer":{"id":100429346,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
        handler.On("GET /customers/100429346/subscriptions.json", HttpStatusCode.OK,
            """[{"subscription":{"id":95841995,"state":"canceled","canceled_at":"2026-12-22T15:04:57+05:00","product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}]""");
        handler.On("POST /subscriptions.json", HttpStatusCode.Created,
            """{"subscription":{"id":95842500,"state":"active","product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}""");

        var outcome = await service.SubscribeAsync(new SubscribeRequest(Username, Username, "eshop-pro"));

        Assert.IsTrue(outcome.WasNewlyCreated);
        Assert.AreEqual(95842500, outcome.Subscription.Id);
    }

    [TestMethod]
    public async Task Subscribe_ThrowsPlanNotFound_ForUnknownHandle()
    {
        var (service, handler) = CreateService();
        RouteCatalog(handler);
        handler.On("GET /customers/lookup.json", HttpStatusCode.OK,
            """{"customer":{"id":100429346,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
        handler.On("GET /customers/100429346/subscriptions.json", HttpStatusCode.OK, "[]");

        await Assert.ThrowsExceptionAsync<MaxioPlanNotFoundException>(
            () => service.SubscribeAsync(new SubscribeRequest(Username, Username, "no-such-plan")));
    }

    [TestMethod]
    public async Task GetSubscriptions_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        var (service, handler) = CreateService();
        handler.On("GET /customers/lookup.json", HttpStatusCode.NotFound, "");

        var subscriptions = await service.GetSubscriptionsAsync(Username);

        Assert.AreEqual(0, subscriptions.Count);
    }

    [TestMethod]
    public async Task GetSubscriptions_ReturnsCustomerSubscriptions()
    {
        var (service, handler) = CreateService();
        handler.On("GET /customers/lookup.json", HttpStatusCode.OK,
            """{"customer":{"id":100429346,"reference":"demouser@microsoft.com"}}""");
        handler.On("GET /customers/100429346/subscriptions.json", HttpStatusCode.OK,
            """[{"subscription":{"id":95841995,"state":"active","product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}},{"subscription":{"id":95842500,"state":"canceled","product":{"id":7131000,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}}]""");

        var subscriptions = await service.GetSubscriptionsAsync(Username);

        Assert.AreEqual(2, subscriptions.Count);
        Assert.AreEqual("eshop-pro", subscriptions[0].Product?.Handle);
    }

    [TestMethod]
    public void SplitName_DerivesNamesFromEmailLocalPart()
    {
        var (first, last) = MaxioSubscriptionBillingService.SplitName("john.smith@example.com");
        Assert.AreEqual("John", first);
        Assert.AreEqual("Smith", last);

        var (singleFirst, singleLast) = MaxioSubscriptionBillingService.SplitName("demouser");
        Assert.AreEqual("Demouser", singleFirst);
        Assert.AreEqual("Customer", singleLast);
    }
}