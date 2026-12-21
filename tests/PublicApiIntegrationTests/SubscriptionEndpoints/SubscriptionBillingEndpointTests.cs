using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.UnitTests.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests for the Maxio subscription billing endpoints. The real
/// <see cref="IMaxioClient"/> is replaced with the in-memory fake from the unit test
/// project, so no network access is needed; Maxio settings come from dummy environment
/// variables (values never contain real credentials).
/// </summary>
[TestClass]
public class SubscriptionBillingEndpointTests
{
    private const string TestUser = "demouser@microsoft.com";

    private static WebApplicationFactory<Program> _factory = null!;
    private static FakeMaxioClient _maxio = null!;
    private static HttpClient _client = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _maxio = new FakeMaxioClient();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Deterministic Maxio settings for the app under test. These override any
            // developer machine user-secrets/env values so the tests are hermetic; the
            // fake IMaxioClient below means no real Maxio calls are ever made.
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "integration-test-api-key",
                    ["Maxio:Subdomain"] = "integration-test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:SignupCardNumber"] = ""
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IMaxioClient>(_maxio);
            });
        });

        // Use an https base address: the app enforces HTTPS redirection, and .NET's
        // HttpClient strips the Authorization header on cross-scheme (http→https)
        // redirects, which would break every authenticated request in the test host.
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    [TestInitialize]
    public void TestInitialize()
    {
        _maxio.Reset();
        _maxio.AddProduct("basic-plan", "test-family", 2900);
        _maxio.AddProduct("pro-plan", "test-family", 29900);
        _client.DefaultRequestHeaders.Authorization = null;
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _factory.Dispose();
    }

    private static void AuthenticateAsNormalUser()
    {
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    private static StringContent JsonBody(object payload) =>
        new(System.Text.Json.JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task GetSubscriptionPlans_ReturnsUnauthorizedWithoutToken()
    {
        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task GetSubscriptionPlans_ReturnsPlansOfConfiguredFamily()
    {
        AuthenticateAsNormalUser();

        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.SubscriptionPlans.Count);

        // Sorted by price ascending.
        Assert.AreEqual("basic-plan", model.SubscriptionPlans[0].Handle);
        Assert.AreEqual(2900, model.SubscriptionPlans[0].PriceInCents);
        Assert.AreEqual(29.00m, model.SubscriptionPlans[0].Price);

        Assert.AreEqual("pro-plan", model.SubscriptionPlans[1].Handle);
        Assert.AreEqual(29900, model.SubscriptionPlans[1].PriceInCents);
        Assert.AreEqual(299.00m, model.SubscriptionPlans[1].Price);
        Assert.AreEqual("month", model.SubscriptionPlans[1].IntervalUnit);
    }

    [TestMethod]
    public async Task CreateSubscription_ReturnsUnauthorizedWithoutToken()
    {
        var response = await _client.PostAsync("api/subscriptions", JsonBody(new { productHandle = "pro-plan" }));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_CreatesSubscriptionForAuthenticatedUser()
    {
        AuthenticateAsNormalUser();

        var response = await _client.PostAsync("api/subscriptions", JsonBody(new { productHandle = "pro-plan" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual("pro-plan", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual($"eshoponweb:{TestUser}:pro-plan", model.Subscription.Reference);

        // Customer + subscription were created in Maxio (fake) exactly once.
        Assert.AreEqual(1, _maxio.CreateCustomerCallCount);
        Assert.AreEqual(1, _maxio.CreateSubscriptionCallCount);
        Assert.IsTrue(_maxio.CustomersByReference.ContainsKey($"eshoponweb:{TestUser}"));
    }

    [TestMethod]
    public async Task CreateSubscription_IsIdempotent_OnRepeatedCalls()
    {
        AuthenticateAsNormalUser();

        var first = await _client.PostAsync("api/subscriptions", JsonBody(new { productHandle = "pro-plan" }));
        var second = await _client.PostAsync("api/subscriptions", JsonBody(new { productHandle = "pro-plan" }));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode); // already subscribed

        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.AreEqual(firstModel!.Subscription.Id, secondModel!.Subscription.Id);
        Assert.AreEqual(1, _maxio.CreateCustomerCallCount);   // no duplicate customer
        Assert.AreEqual(1, _maxio.CreateSubscriptionCallCount); // no duplicate subscription
    }

    [TestMethod]
    public async Task CreateSubscription_ReturnsBadRequestWithoutPlanHandle()
    {
        AuthenticateAsNormalUser();

        var response = await _client.PostAsync("api/subscriptions", JsonBody(new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var error = body.FromJson<ErrorDetails>();
        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "plan handle is required");
    }

    [TestMethod]
    public async Task CreateSubscription_ReturnsNotFoundForUnknownPlan()
    {
        AuthenticateAsNormalUser();

        var response = await _client.PostAsync("api/subscriptions", JsonBody(new { productHandle = "no-such-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _maxio.CreateCustomerCallCount); // plan validated before any customer is created
    }

    [TestMethod]
    public async Task CreateSubscription_IgnoresIdentityFieldsSentInRequestBody()
    {
        AuthenticateAsNormalUser();

        // A malicious body must not be able to subscribe on behalf of another user.
        var response = await _client.PostAsync("api/subscriptions", JsonBody(new
        {
            productHandle = "pro-plan",
            userName = "admin@microsoft.com",
            email = "attacker@example.com"
        }));

        response.EnsureSuccessStatusCode();

        Assert.IsTrue(_maxio.CustomersByReference.ContainsKey($"eshoponweb:{TestUser}"));
        Assert.IsFalse(_maxio.CustomersByReference.ContainsKey("eshoponweb:admin@microsoft.com"));
    }

    [TestMethod]
    public async Task GetMySubscriptions_ReturnsUnauthorizedWithoutToken()
    {
        var response = await _client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task GetMySubscriptions_ReturnsEmptyListForUserWithoutCustomer()
    {
        AuthenticateAsNormalUser();

        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(0, model.Subscriptions.Count);
    }

    [TestMethod]
    public async Task GetMySubscriptions_ReturnsSubscribedPlansForUser()
    {
        AuthenticateAsNormalUser();

        await _client.PostAsync("api/subscriptions", JsonBody(new { productHandle = "basic-plan" }));

        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(1, model.Subscriptions.Count);
        Assert.AreEqual("basic-plan", model.Subscriptions[0].PlanHandle);
        Assert.AreEqual(2900, model.Subscriptions[0].PriceInCents);
        Assert.AreEqual("active", model.Subscriptions[0].State);
    }
}