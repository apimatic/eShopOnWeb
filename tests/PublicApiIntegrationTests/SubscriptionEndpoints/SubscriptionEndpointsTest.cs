using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoUser = "demouser@microsoft.com";

    private SubscriptionApiFactory _factory = null!;

    [TestInitialize]
    public void Initialize() => _factory = new SubscriptionApiFactory();

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    [TestMethod]
    public async Task EveryEndpointRequiresAToken()
    {
        var client = _factory.CreateApiClient();

        var plans = await client.GetAsync("api/subscription-plans");
        var mine = await client.GetAsync("api/my-subscriptions");
        var subscribe = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribe.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredProductFamily()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
        CollectionAssert.AreEqual(new[] { "fake-card-only", "fake-basic", "fake-pro" },
            model.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var pro = model.SubscriptionPlans.Single(p => p.Handle == "fake-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(pro.RequiresPaymentMethod);
        Assert.IsTrue(model.SubscriptionPlans.Single(p => p.Handle == "fake-card-only").RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribeEnrolsTheCallerAndConfirmsPlanPriceStateAndNextBillingDate()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(model.Created);
        Assert.IsTrue(model.Subscription.Id > 0);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("fake-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.IsNotNull(model.Subscription.NextBillingAt);

        // The Maxio customer is keyed by the caller's identity from the token.
        Assert.AreEqual(1, _factory.Maxio.CustomerCount);
        Assert.AreEqual(DemoUser, _factory.Maxio.CustomerReference(0));
        Assert.AreEqual(1, _factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsTheExistingSubscription()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsFalse(secondModel.Created);
        Assert.AreEqual(firstModel.Subscription.Id, secondModel.Subscription.Id);
        Assert.AreEqual(1, _factory.Maxio.CustomerCount);
        Assert.AreEqual(1, _factory.Maxio.SubscriptionCount);
        Assert.AreEqual(1, _factory.Maxio.CountRequests("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task DoubleClickCreatesExactlyOneCustomerAndOneSubscription()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _factory.Maxio.CustomerCount);
        Assert.AreEqual(1, _factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ASecondInstanceCannotCreateADuplicate()
    {
        // Two hosts share one Maxio site but no memory, like two instances behind a load balancer:
        // the per-buyer lock cannot help, so this relies on Maxio's unique references.
        using var otherInstance = new SubscriptionApiFactory(_factory.Maxio);
        var sharedMaxio = _factory.Maxio;
        var first = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var clientB = otherInstance.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            (i % 2 == 0 ? first : clientB).PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""))));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), "every request should succeed");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, sharedMaxio.CustomerCount);
        Assert.AreEqual(1, sharedMaxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ABuyerCanHoldSubscriptionsToDifferentPlans()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var pro = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));
        var basic = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-basic"}"""));

        Assert.AreEqual(HttpStatusCode.Created, pro.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, basic.StatusCode);
        Assert.AreEqual(1, _factory.Maxio.CustomerCount);
        Assert.AreEqual(2, _factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ABuyerCanSubscribeAgainAfterTheirSubscriptionWasCanceled()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));
        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        _factory.Maxio.SetSubscriptionState(firstModel.Subscription.Id, "canceled");

        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreNotEqual(firstModel.Subscription.Id, secondModel.Subscription.Id);
        Assert.AreEqual(2, _factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task MySubscriptionsShowsOnlyTheCallersSubscriptions()
    {
        var demoUser = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var admin = _factory.CreateClientFor(ApiTokenHelper.GetAdminUserToken());
        await demoUser.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));
        await admin.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-basic"}"""));

        var response = await demoUser.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, model.Subscriptions.Count);
        Assert.AreEqual("fake-pro", model.Subscriptions[0].PlanHandle);
        Assert.AreEqual("active", model.Subscriptions[0].State);
        Assert.AreEqual(2, _factory.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForABuyerWhoNeverSubscribed()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, model.Subscriptions.Count);
        // Reading must not create a billing customer as a side effect.
        Assert.AreEqual(0, _factory.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task UnknownPlanIsNotFound()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"no-such-plan"}"""));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.CustomerCount);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"planHandle":"  "}""")]
    [DataRow("{not json")]
    public async Task InvalidRequestIsBadRequest(string body)
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task PlanRequiringAPaymentMethodIsRefused()
    {
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-card-only"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task RejectionByMaxioIsRelayedAsUnprocessableEntity()
    {
        _factory.Maxio.CreateSubscriptionFailure = (HttpStatusCode.UnprocessableEntity,
            """{"errors":["No payment method was on file for the $299.00 balance"]}""");
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = (await response.Content.ReadAsStringAsync()).FromJson<ErrorDetails>()!;
        Assert.AreEqual("No payment method was on file for the $299.00 balance", error.Message);
    }

    [TestMethod]
    public async Task MaxioOutageIsServiceUnavailableWithoutLeakingUpstreamDetail()
    {
        _factory.Maxio.CreateSubscriptionFailure = (HttpStatusCode.InternalServerError, "upstream stack trace");
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("upstream stack trace"));
        // The POST is not retried by the transport: exactly one attempt reached Maxio.
        Assert.AreEqual(1, _factory.Maxio.CountRequests("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MissingConfigurationIsServiceUnavailableAndMakesNoCalls()
    {
        _factory.WithSetting("Maxio:ApiKey", "");
        var client = _factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetAsync("api/subscription-plans");
        var subscribe = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"fake-pro"}"""));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, subscribe.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ExistingEndpointsWorkWithoutMaxioConfiguration()
    {
        _factory.WithSetting("Maxio:ApiKey", "").WithSetting("Maxio:BaseUrl", "").WithSetting("Maxio:ProductFamilyHandle", "");

        var response = await _factory.CreateApiClient().GetAsync("api/catalog-brands");

        response.EnsureSuccessStatusCode();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
