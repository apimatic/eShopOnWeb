using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly FakeSubscriptionBillingService _fakeBillingService = new();

    private static string UserToken => ApiTokenHelper.GetNormalUserToken();

    private WebApplicationFactory<Program> CreateFactory()
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                var descriptor = services.SingleOrDefault(service =>
                    service.ServiceType == typeof(ISubscriptionBillingService));
                if (descriptor is not null)
                {
                    services.Remove(descriptor);
                }

                services.AddScoped<ISubscriptionBillingService>(_ => _fakeBillingService);
            });
        });
    }

    private static HttpRequestMessage WithUser(HttpMethod method, string uri, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", UserToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    /// <summary>
    /// Creates a test client whose BaseAddress is https. The app calls
    /// UseHttpsRedirection(), and TestServer has no https endpoint of its own,
    /// so a plain http request would be 307-redirected — and HttpClient strips
    /// the Authorization header when a redirect changes the origin, which would
    /// make every token-bearing request arrive unauthenticated (401).
    /// </summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> application)
    {
        var client = application.CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    // --- GET /api/subscription-plans -----------------------------------------

    [TestMethod]
    public async Task SubscriptionPlans_RequireAuthentication()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnPlansForAuthenticatedUser()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).SendAsync(WithUser(HttpMethod.Get, "api/subscription-plans"));

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.Plans.Count);
        var pro = model.Plans.Single(plan => plan.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("$299.00", pro.Price);
        Assert.AreEqual("$299.00 per month", pro.BillingSummary);
    }

    // --- POST /api/subscriptions ---------------------------------------------

    [TestMethod]
    public async Task Subscribe_RequiresAuthentication()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).PostAsJsonAsync("api/subscriptions", new { productHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _fakeBillingService.SubscribeCalls.Count);
    }

    [TestMethod]
    public async Task Subscribe_CreatesSubscriptionAndConfirmsPlanDetails()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).SendAsync(
            WithUser(HttpMethod.Post, "api/subscriptions", new { productHandle = "eshop-pro" }));

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();

        Assert.IsNotNull(model);
        Assert.IsTrue(model.WasCreated);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual("$299.00", model.Subscription.Price);
        Assert.IsNotNull(model.Subscription.NextBillingDate);

        // The caller's identity comes from the token (the test user's name claim).
        CollectionAssert.Contains(_fakeBillingService.SubscribeCalls, "demouser@microsoft.com|eshop-pro");
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotent_SecondCallReturnsExistingSubscription()
    {
        using var application = CreateFactory();
        var client = CreateClient(application);

        var first = await client.SendAsync(WithUser(HttpMethod.Post, "api/subscriptions", new { productHandle = "eshop-pro" }));
        var second = await client.SendAsync(WithUser(HttpMethod.Post, "api/subscriptions", new { productHandle = "eshop-pro" }));

        first.EnsureSuccessStatusCode();
        second.EnsureSuccessStatusCode();

        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();

        Assert.IsTrue(firstModel!.WasCreated);
        Assert.IsFalse(secondModel!.WasCreated);
        Assert.AreEqual(firstModel.Subscription.Id, secondModel.Subscription.Id);
        Assert.AreEqual(1, _fakeBillingService.SubscriptionsByUser["demouser@microsoft.com"].Count);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsNotFoundForUnknownPlan()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).SendAsync(
            WithUser(HttpMethod.Post, "api/subscriptions", new { productHandle = "no-such-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    // --- GET /api/my-subscriptions -------------------------------------------

    [TestMethod]
    public async Task MySubscriptions_RequireAuthentication()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsEmpty_WhenUserNeverSubscribed()
    {
        using var application = CreateFactory();
        var response = await CreateClient(application).SendAsync(WithUser(HttpMethod.Get, "api/my-subscriptions"));

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(0, model.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptions_ReflectSubscriptionMadeThroughSubscribeEndpoint()
    {
        using var application = CreateFactory();
        var client = CreateClient(application);

        await client.SendAsync(WithUser(HttpMethod.Post, "api/subscriptions", new { productHandle = "eshop-pro" }));

        var response = await client.SendAsync(WithUser(HttpMethod.Get, "api/my-subscriptions"));
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(1, model.Subscriptions.Count);
        var subscription = model.Subscriptions[0];
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingDate);
    }
}