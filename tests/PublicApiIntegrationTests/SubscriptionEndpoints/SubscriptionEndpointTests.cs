using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.MaxioBilling;
using Microsoft.eShopWeb.MaxioBilling.Models;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private static WebApplicationFactory<Program> _application = null!;
    private static FakeSubscriptionManager _fake = null!;
    private static string _httpsOrigin = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext testContext)
    {
        _fake = new FakeSubscriptionManager();
        _application = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddScoped<ISubscriptionManager>(_ => _fake);
                });
            });

        // The app calls UseHttpsRedirection(), so http requests are 307-redirected to the
        // test host's https port — and .NET's HttpClient strips the Authorization header
        // on that cross-origin redirect, which would fail every authenticated request.
        // Resolve the https origin once (via an anonymous probe request's final URI) and
        // let test clients talk to it directly.
        var httpBase = _application.CreateClient().BaseAddress!.ToString().TrimEnd('/');
        using var probeResponse = _application.CreateClient()
            .GetAsync("api/subscription-plans")
            .GetAwaiter()
            .GetResult();
        var finalUri = probeResponse.RequestMessage?.RequestUri;
        _httpsOrigin = finalUri is not null && finalUri.Scheme == "https"
            ? finalUri.GetLeftPart(UriPartial.Authority)
            : httpBase;
    }

    [TestInitialize]
    public void TestInitialize()
    {
        _fake.Plans.Clear();
        _fake.Subscriptions.Clear();
        _fake.Outcomes.Clear();
        _fake.SubscribeCalls.Clear();
        _fake.OutcomeFactory = null;
        _fake.SubscribeException = null;
    }

    private static HttpClient AuthenticatedClient()
    {
        var client = _application.CreateClient();
        client.BaseAddress = new Uri(_httpsOrigin + "/");
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    // -------------------------------------------------------------------
    // GET /api/subscription-plans
    // -------------------------------------------------------------------

    [TestMethod]
    public async Task SubscriptionPlans_RequireAuthentication()
    {
        var client = _application.CreateClient();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnPlansFromMaxioFamily()
    {
        _fake.Plans.Add(new SubscriptionPlanInfo(7126957, "eshop-pro", "Pro Plan", "Pro", 29900, 1, "month", false));
        _fake.Plans.Add(new SubscriptionPlanInfo(7126958, "basic-plan", "Basic Plan", null, 2900, 1, "month", false));

        var response = await AuthenticatedClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.AreEqual(2, model!.SubscriptionPlans.Count);
        Assert.AreEqual("eshop-pro", model.SubscriptionPlans[0].Handle);
        Assert.AreEqual("Pro Plan", model.SubscriptionPlans[0].Name);
        Assert.AreEqual(29900, model.SubscriptionPlans[0].PriceInCents);
        Assert.AreEqual("month", model.SubscriptionPlans[0].IntervalUnit);
        Assert.AreEqual("basic-plan", model.SubscriptionPlans[1].Handle);
    }

    // -------------------------------------------------------------------
    // POST /api/subscriptions
    // -------------------------------------------------------------------

    [TestMethod]
    public async Task Subscribe_RequireAuthentication()
    {
        var client = _application.CreateClient();

        var response = await client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_CreatesSubscriptionForAuthenticatedUser()
    {
        var response = await AuthenticatedClient().PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsTrue(model!.Created);
        Assert.IsNotNull(model.Subscription);
        Assert.AreEqual(9001, model.Subscription!.Id);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.IsNotNull(model.Subscription.NextBillingAt);
        Assert.AreEqual(424242, model.MaxioCustomerId);

        Assert.AreEqual(1, _fake.SubscribeCalls.Count);
        Assert.AreEqual("eshop-pro", _fake.SubscribeCalls[0].PlanHandle);
        Assert.AreEqual("demouser@microsoft.com", _fake.SubscribeCalls[0].Email);
        Assert.IsFalse(string.IsNullOrWhiteSpace(_fake.SubscribeCalls[0].UserId));
        Guid.Parse(_fake.SubscribeCalls[0].UserId); // identity user ids are GUIDs
    }

    [TestMethod]
    public async Task Subscribe_ReturnsOkWithoutCreating_WhenSubscriptionAlreadyExists()
    {
        _fake.OutcomeFactory = planHandle => new SubscribeOutcome(
            new SubscriptionInfo(9002, "active", planHandle, planHandle, 29900, 1, "month", "USD",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30), DateTimeOffset.UtcNow.AddDays(30),
                DateTimeOffset.UtcNow, false),
            424242,
            Created: false);

        var response = await AuthenticatedClient().PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsFalse(model!.Created);
        Assert.AreEqual(9002, model.Subscription!.Id);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsNotFound_WhenPlanIsUnknown()
    {
        _fake.SubscribeException = new PlanNotFoundException("no-such-plan");

        var response = await AuthenticatedClient().PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"no-such-plan\"}"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsBadRequest_WhenPlanHandleIsMissing()
    {
        var response = await AuthenticatedClient().PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"\"}"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _fake.SubscribeCalls.Count);
    }

    // -------------------------------------------------------------------
    // GET /api/my-subscriptions
    // -------------------------------------------------------------------

    [TestMethod]
    public async Task MySubscriptions_RequireAuthentication()
    {
        var client = _application.CreateClient();

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnCallerSubscriptions()
    {
        _fake.Subscriptions.Add(new SubscriptionInfo(
            9003, "active", "eshop-pro", "Pro Plan", 29900, 1, "month", "USD",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30), DateTimeOffset.UtcNow.AddDays(30),
            DateTimeOffset.UtcNow, false));

        var response = await AuthenticatedClient().GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.AreEqual(1, model!.Subscriptions.Count);
        Assert.AreEqual(9003, model.Subscriptions[0].Id);
        Assert.AreEqual("eshop-pro", model.Subscriptions[0].PlanHandle);
        Assert.AreEqual("active", model.Subscriptions[0].State);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnEmptyList_WhenUserHasNoSubscriptions()
    {
        var response = await AuthenticatedClient().GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.AreEqual(0, model!.Subscriptions.Count);
    }

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");
}