using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests for the Maxio-backed subscription endpoints, running the real
/// PublicApi host (with in-memory Identity) against a fake Maxio client.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Demouser = "demouser@microsoft.com";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private FakeMaxioClient _fake = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void TestInitialize()
    {
        _fake = new FakeMaxioClient();
        _fake.Products.Add(new MaxioProduct
        {
            Id = 7126957,
            Handle = "eshop-pro",
            Name = "Pro Plan",
            Description = "Pro plan for eShopOnWeb shoppers",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        });
        _fake.Products.Add(new MaxioProduct
        {
            Id = 7126958,
            Handle = "basic-plan",
            Name = "Basic Plan",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month"
        });

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:ApiKey"] = "test-key"
            }));
            builder.ConfigureTestServices(services =>
            {
                // Swap the real Maxio HTTP client for the in-memory fake.
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IMaxioClient)).ToList())
                {
                    services.Remove(descriptor);
                }

                services.AddSingleton<IMaxioClient>(_fake);
            });
        });

        // Use an https base address: the app 307-redirects http→https and HttpClient
        // strips the Authorization header across a scheme change, which would make
        // every authenticated request arrive unauthenticated.
        _client = CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    private HttpClient CreateClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new System.Uri("https://localhost")
    });

    [TestCleanup]
    public void TestCleanup()
    {
        _factory.Dispose();
    }

    // --- GET /api/subscription-plans ---

    [TestMethod]
    public async Task PlansRequiresAuthentication()
    {
        var anonymousClient = CreateClient();
        var response = await anonymousClient.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PlansReturnsConfiguredFamilyPlans()
    {
        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = Deserialize<ListSubscriptionPlansResponse>(await response.Content.ReadAsStringAsync());

        Assert.AreEqual(2, model!.SubscriptionPlans.Count);
        Assert.AreEqual("test-family", _fake.LastRequestedFamilyHandle);

        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(7126957, pro.Id);
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.AreEqual("USD", pro.Currency);
    }

    // --- POST /api/subscriptions ---

    [TestMethod]
    public async Task SubscribeRequiresAuthentication()
    {
        var anonymousClient = CreateClient();
        var response = await anonymousClient.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscription()
    {
        var response = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        response.EnsureSuccessStatusCode();

        var model = Deserialize<SubscribeResponse>(await response.Content.ReadAsStringAsync());

        Assert.IsFalse(model!.AlreadySubscribed);
        Assert.IsNotNull(model.Subscription);
        Assert.AreEqual("active", model.Subscription!.State);
        Assert.AreEqual("Pro Plan", model.Subscription.ProductName);
        Assert.AreEqual("eshop-pro", model.Subscription.ProductHandle);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual(299.00m, model.Subscription.Balance);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.IsNotNull(model.Subscription.NextBillingAt);
        Assert.IsNotNull(model.Subscription.CreatedAt);

        // Exactly one Maxio customer, keyed by the eShopOnWeb user's identity id.
        Assert.AreEqual(1, _fake.CustomerCreateCalls);
        Assert.AreEqual(1, _fake.SubscriptionCreateCalls);

        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByNameAsync(Demouser);
        Assert.IsNotNull(user);
        Assert.IsTrue(_fake.Customers.ContainsKey(user!.Id), "Maxio customer reference should be the user's identity id.");

        // Subscription was requested against the plan handle with remittance collection (no card capture).
        Assert.AreEqual("eshop-pro", _fake.LastSubscriptionRequest!.ProductHandle);
        Assert.AreEqual("remittance", _fake.LastSubscriptionRequest.PaymentCollectionMethod);
        Assert.AreEqual(_fake.Customers[user.Id].Id, _fake.LastSubscriptionRequest.CustomerId);
    }

    [TestMethod]
    public async Task SubscribeTwiceDoesNotCreateDuplicates()
    {
        var first = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        first.EnsureSuccessStatusCode();
        var firstModel = Deserialize<SubscribeResponse>(await first.Content.ReadAsStringAsync());

        var second = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        second.EnsureSuccessStatusCode();
        var secondModel = Deserialize<SubscribeResponse>(await second.Content.ReadAsStringAsync());

        Assert.IsFalse(firstModel!.AlreadySubscribed);
        Assert.IsTrue(secondModel!.AlreadySubscribed);
        Assert.AreEqual(firstModel.Subscription!.Id, secondModel.Subscription!.Id);
        Assert.AreEqual(1, _fake.CustomerCreateCalls);
        Assert.AreEqual(1, _fake.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task SubscribeByPlanIdWorks()
    {
        var response = await _client.PostAsync("api/subscriptions", JsonContent("{\"planId\":7126958}"));
        response.EnsureSuccessStatusCode();

        var model = Deserialize<SubscribeResponse>(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("Basic Plan", model!.Subscription!.ProductName);
        Assert.AreEqual(29.00m, model.Subscription.Price);
        // The plan was resolved by id within the family; the request identifies it by its
        // stable handle (the service prefers handles over numeric ids).
        Assert.AreEqual("basic-plan", _fake.LastSubscriptionRequest!.ProductHandle);
        Assert.IsNull(_fake.LastSubscriptionRequest.ProductId);
    }

    [TestMethod]
    public async Task SubscribeWithoutPlanSelectorReturnsBadRequest()
    {
        var response = await _client.PostAsync("api/subscriptions", JsonContent("{}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _fake.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanReturnsNotFound()
    {
        var response = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"does-not-exist\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _fake.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task SubscribeMapsMaxioValidationErrorToUpstreamStatus()
    {
        _fake.SubscriptionCreateInterceptor = _ => new MaxioApiException(422, "No payment method was on file for the $299.00 balance");

        var response = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        // .NET's HttpStatusCode enum has no 422 member.
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "No payment method was on file");
    }

    // --- GET /api/my-subscriptions ---

    [TestMethod]
    public async Task MySubscriptionsRequiresAuthentication()
    {
        var anonymousClient = CreateClient();
        var response = await anonymousClient.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForNewUser()
    {
        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = Deserialize<ListMySubscriptionsResponse>(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, model!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsReflectsSubscribedPlan()
    {
        var subscribe = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        subscribe.EnsureSuccessStatusCode();

        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = Deserialize<ListMySubscriptionsResponse>(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, model!.Subscriptions.Count);

        var subscription = model.Subscriptions.Single();
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual("Pro Plan", subscription.ProductName);
        Assert.AreEqual(299.00m, subscription.Price);
        Assert.IsNotNull(subscription.NextBillingAt);
    }

    [TestMethod]
    public async Task MySubscriptionsAreScopedToTheCallingUser()
    {
        // demouser subscribes...
        var subscribe = await _client.PostAsync("api/subscriptions", JsonContent("{\"planHandle\":\"eshop-pro\"}"));
        subscribe.EnsureSuccessStatusCode();

        // ...a different caller must not see it.
        var otherClient = CreateClient();
        otherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var response = await otherClient.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = Deserialize<ListMySubscriptionsResponse>(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, model!.Subscriptions.Count);
    }

    private static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

    private static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);
}
