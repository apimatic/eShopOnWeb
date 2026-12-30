using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PublicApiIntegrationTests.SubscriptionEndpoints.MaxioStub;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTest
{
    private const string User = "demouser@microsoft.com";
    private const int CustomerId = 10;

    private static MaxioStub KnownCustomer() => new MaxioStub()
        .On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro", "basic-plan"))
        .On($"GET {LookupPath}", HttpStatusCode.OK, Customer(CustomerId, User));

    // ------------------------------------------------------------------ subscribe

    [TestMethod]
    public async Task SubscribeReturnsHeldSubscriptionWithoutCreatingAnother()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "eshop-pro")));

        var result = await stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(result.Created);
        Assert.AreEqual(7, result.Subscription.Id);
        Assert.AreEqual(0, stub.Count("POST", SubscriptionsPath));
        Assert.AreEqual(0, stub.Count("POST", CustomersPath));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerThenSubscriptionOnceEach()
    {
        var stub = new MaxioStub()
            .On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro", "basic-plan"))
            .On($"GET {LookupPath}", HttpStatusCode.NotFound, "")
            .On($"POST {CustomersPath}", HttpStatusCode.Created, Customer(CustomerId, User))
            // a canceled subscription on the same plan is not "held": a new one is created
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((3, "canceled", "eshop-pro")))
            .On($"POST {SubscriptionsPath}", HttpStatusCode.Created, Subscription(8, "active", "eshop-pro"));

        var result = await stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual(8, result.Subscription.Id);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.IsTrue(result.Subscription.IsActive);
        Assert.AreEqual(299m, result.Subscription.Price);
        Assert.IsNotNull(result.Subscription.NextBillingAt);
        Assert.AreEqual(1, stub.Count("POST", CustomersPath));
        Assert.AreEqual(1, stub.Count("POST", SubscriptionsPath));

        var customerBody = stub.Requests.Single(r => r.Method == HttpMethod.Post && PathOf(r.Uri) == CustomersPath).Body!;
        StringAssert.Contains(customerBody, $"\"reference\":\"{User}\"");
        var subscriptionBody = stub.Requests.Single(r => r.Method == HttpMethod.Post && PathOf(r.Uri) == SubscriptionsPath).Body!;
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, $"\"customer_id\":{CustomerId}");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneSubscription()
    {
        var created = 0;
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", _ => Json(HttpStatusCode.OK,
                Volatile.Read(ref created) == 0 ? "[]" : SubscriptionList((9, "active", "eshop-pro"))))
            .On($"POST {SubscriptionsPath}", _ =>
            {
                Interlocked.Increment(ref created);
                return Json(HttpStatusCode.Created, Subscription(9, "active", "eshop-pro"));
            });
        var service = stub.CreateService();

        var results = await Task.WhenAll(
            service.SubscribeAsync(User, "eshop-pro", CancellationToken.None),
            service.SubscribeAsync(User, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(1, stub.Count("POST", SubscriptionsPath));
        Assert.AreEqual(1, results.Count(r => r.Created));
        Assert.IsTrue(results.All(r => r.Subscription.Id == 9));
    }

    [TestMethod]
    public async Task SubscribeRejectsAHandleOutsideTheFamilyBeforeAnyWrite()
    {
        var stub = KnownCustomer();

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => stub.CreateService().SubscribeAsync(User, "not-a-plan", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.BadRequest, ex.HttpStatus);
        Assert.AreEqual(0, stub.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task DroppedCreateIsSettledByReadingBack()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, "[]")
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((11, "active", "eshop-pro")))
            .On($"POST {SubscriptionsPath}", _ => throw new HttpRequestException("connection reset"));

        var result = await stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual(11, result.Subscription.Id);
        Assert.AreEqual(1, stub.Count("POST", SubscriptionsPath));
    }

    [TestMethod]
    public async Task DroppedCreateWithNothingToFindIsAnUnknownOutcomeNotASuccess()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, "[]")
            .On($"POST {SubscriptionsPath}", _ => throw new HttpRequestException("connection reset"));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailure.OutcomeUnknown, ex.Failure);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.HttpStatus);
        Assert.AreEqual(1, stub.Count("POST", SubscriptionsPath));
    }

    [TestMethod]
    public async Task CreateAnswered503IsSentOnceAndStands()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, "[]")
            .On($"POST {SubscriptionsPath}", HttpStatusCode.ServiceUnavailable, "{\"errors\":[\"down\"]}");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailure.ProviderUnavailable, ex.Failure);
        Assert.AreEqual(1, stub.Count("POST", SubscriptionsPath)); // the SDK would resend a POST on 503 with retries on
    }

    [TestMethod]
    public async Task CreateRejectedWith422ReturnsMaxiosMessage()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, "[]")
            .On($"POST {SubscriptionsPath}", (HttpStatusCode)422, "{\"errors\":[\"No payment method was on file\"]}");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.HttpStatus);
        Assert.AreEqual("No payment method was on file", ex.Message);
    }

    [TestMethod]
    public async Task CustomerCreateRefusedBecauseItExistsUsesTheExistingCustomer()
    {
        var stub = new MaxioStub()
            .On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro"))
            .On($"GET {LookupPath}", HttpStatusCode.NotFound, "")
            .On($"GET {LookupPath}", HttpStatusCode.OK, Customer(CustomerId, User))
            .On($"POST {CustomersPath}", (HttpStatusCode)422, "{\"errors\":[\"Reference must be unique\"]}")
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((5, "active", "eshop-pro")));

        var result = await stub.CreateService().SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(5, result.Subscription.Id);
        Assert.AreEqual(1, stub.Count("POST", CustomersPath));
    }

    // ------------------------------------------------------------------ switch

    [TestMethod]
    public async Task SwitchSendsTheNewHandleOnce()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "eshop-pro")))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "active", "eshop-pro"))
            .On($"PUT {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "active", "basic-plan"));

        var result = await stub.CreateService().SwitchPlanAsync(User, 7, "basic-plan", CancellationToken.None);

        Assert.AreEqual("basic-plan", result.PlanHandle);
        Assert.AreEqual(1, stub.Count("PUT", SubscriptionPath(7)));
        var body = stub.Requests.Single(r => r.Method == HttpMethod.Put).Body!;
        StringAssert.Contains(body, "\"product_handle\":\"basic-plan\"");
        Assert.IsFalse(body.Contains("product_change_delayed"));
    }

    [TestMethod]
    public async Task SwitchToTheCurrentPlanSendsNothing()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "basic-plan")))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "active", "basic-plan"));

        var result = await stub.CreateService().SwitchPlanAsync(User, 7, "basic-plan", CancellationToken.None);

        Assert.AreEqual("basic-plan", result.PlanHandle);
        Assert.AreEqual(0, stub.Count("PUT", SubscriptionPath(7)));
    }

    [TestMethod]
    public async Task SwitchAnswered500IsNotResent()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "eshop-pro")))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "active", "eshop-pro"))
            .On($"PUT {SubscriptionPath(7)}", HttpStatusCode.InternalServerError, "{\"errors\":[\"boom\"]}");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => stub.CreateService().SwitchPlanAsync(User, 7, "basic-plan", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.BadGateway, ex.HttpStatus);
        Assert.AreEqual(1, stub.Count("PUT", SubscriptionPath(7))); // PUT is retried on 5xx by default: retries are off
    }

    // ------------------------------------------------------------------ cancel

    [TestMethod]
    public async Task CancelOfSomeoneElsesSubscriptionIsNotFoundAndSendsNothing()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "eshop-pro")));

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => stub.CreateService().CancelAsync(User, 999, CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.NotFound, ex.HttpStatus);
        Assert.AreEqual(0, stub.Requests.Count(r => r.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task CancelOfACanceledSubscriptionReturnsItWithoutSending()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "canceled", "eshop-pro")))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "canceled", "eshop-pro"));

        var result = await stub.CreateService().CancelAsync(User, 7, CancellationToken.None);

        Assert.AreEqual("canceled", result.State);
        Assert.IsFalse(result.IsActive);
        Assert.IsNull(result.NextBillingAt);
        Assert.AreEqual(0, stub.Requests.Count(r => r.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task CancelSendsOneDeleteAndReportsTheCanceledState()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "eshop-pro")))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "active", "eshop-pro"))
            .On($"DELETE {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "canceled", "eshop-pro"));

        var result = await stub.CreateService().CancelAsync(User, 7, CancellationToken.None);

        Assert.AreEqual("canceled", result.State);
        Assert.AreEqual(1, stub.Count("DELETE", SubscriptionPath(7)));
        var body = stub.Requests.Single(r => r.Method == HttpMethod.Delete).Body!;
        Assert.IsFalse(body.Contains("cancel_at_end_of_period"));
    }

    [TestMethod]
    public async Task CancelRefusedAsAlreadyCanceledIsTheSuccess()
    {
        var stub = KnownCustomer()
            .On($"GET {CustomerSubscriptionsPath(CustomerId)}", HttpStatusCode.OK, SubscriptionList((7, "active", "eshop-pro")))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "active", "eshop-pro"))
            .On($"GET {SubscriptionPath(7)}", HttpStatusCode.OK, Subscription(7, "canceled", "eshop-pro"))
            .On($"DELETE {SubscriptionPath(7)}", (HttpStatusCode)422, "{\"errors\":[\"The subscription is already canceled\"]}");

        var result = await stub.CreateService().CancelAsync(User, 7, CancellationToken.None);

        Assert.AreEqual("canceled", result.State);
        Assert.AreEqual(1, stub.Count("DELETE", SubscriptionPath(7)));
    }

    // ------------------------------------------------------------------ plans, config

    [TestMethod]
    public async Task PlanListStopsAtThePageCapAndSaysSo()
    {
        var fullPage = Products(Enumerable.Range(0, MaxioSubscriptionBillingService.PlanPageSize).Select(i => $"p{i}").ToArray());
        var stub = new MaxioStub().On($"GET {FamilyPath}", HttpStatusCode.OK, fullPage);

        var catalog = await stub.CreateService().ListPlansAsync(CancellationToken.None);

        Assert.IsTrue(catalog.IsTruncated);
        Assert.AreEqual(MaxioSubscriptionBillingService.PlanPageCap, stub.Count("GET", FamilyPath));
    }

    [TestMethod]
    public async Task PlanListEndsAtAShortPage()
    {
        var stub = new MaxioStub().On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro", "basic-plan"));

        var catalog = await stub.CreateService().ListPlansAsync(CancellationToken.None);

        Assert.IsFalse(catalog.IsTruncated);
        CollectionAssert.AreEqual(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(10m, catalog.Plans[0].Price);
        StringAssert.Contains(stub.Requests[0].Uri.Query, "per_page=200");
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedInsteadOfTheSubdomain()
    {
        var stub = new MaxioStub().On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro"));

        await stub.CreateService(Settings("https://billing-proxy.example.org")).ListPlansAsync(CancellationToken.None);

        Assert.AreEqual("billing-proxy.example.org", stub.Requests[0].Uri.Host);
    }

    [TestMethod]
    public async Task SubdomainBuildsTheHostWhenNoBaseUrlIsSet()
    {
        var stub = new MaxioStub().On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro"));

        await stub.CreateService(Settings(baseUrl: null)).ListPlansAsync(CancellationToken.None);

        Assert.AreEqual("test-site.chargify.com", stub.Requests[0].Uri.Host);
    }

    [TestMethod]
    public void SettingsValidationNamesEachMissingKey()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = null, ProductFamilyHandle = "" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void SettingsValidationAcceptsBaseUrlInsteadOfSubdomain()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://x.example", ProductFamilyHandle = "f" });

        Assert.IsTrue(result.Succeeded);
    }
}
