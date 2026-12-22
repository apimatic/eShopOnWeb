using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private const string DemoUser = "demouser@microsoft.com";

    private static (WebApplicationFactory<Program> Factory, FakeMaxioBillingClient Fake) CreateFactory()
    {
        var fake = new FakeMaxioBillingClient();

        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Maxio:ApiKey", "test-api-key");
                builder.UseSetting("Maxio:Subdomain", "test-site");
                builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IMaxioBillingClient>(fake);
                });
            });

        return (factory, fake);
    }

    /// <summary>
    /// Creates a client bound to the HTTPS endpoint directly. Going through HTTP would
    /// hit UseHttpsRedirection's 307, and .NET strips the Authorization header on
    /// cross-scheme redirects.
    /// </summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    private static HttpRequestMessage Authenticated(HttpMethod method, string uri, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return request;
    }

    [TestMethod]
    public async Task ListPlans_RequiresAuthentication()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListPlans_ReturnsNonArchivedPlans()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.SendAsync(Authenticated(HttpMethod.Get, "api/subscription-plans"));
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.SubscriptionPlans.Count, "Archived plans must be filtered out.");

        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("$299.00", pro.FormattedPrice);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(pro.RequireCreditCard);
    }

    [TestMethod]
    public async Task Subscribe_CreatesCustomerAndSubscription()
    {
        var (factory, fake) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "eshop-pro" }));
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(model);
        Assert.IsTrue(model.CreatedNew);
        Assert.AreEqual(1, fake.CreateCustomerCallCount);
        Assert.AreEqual(1, fake.CreateSubscriptionCallCount);

        Assert.IsNotNull(model.Subscription);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.ProductHandle);
        Assert.AreEqual(29900, model.Subscription.ProductPriceInCents);
        Assert.AreEqual("$299.00", model.Subscription.FormattedProductPrice);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.IsNotNull(model.Subscription.NextBillingDate, "A next billing date must be confirmed back to the user.");

        Assert.AreEqual(model.CustomerId, model.Subscription.CustomerId);
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotent_ForSamePlan()
    {
        var (factory, fake) = CreateFactory();
        using var client = CreateClient(factory);

        var first = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "eshop-pro" }));
        first.EnsureSuccessStatusCode();
        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        // Simulate a double-click: subscribing again to the same plan.
        var second = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "eshop-pro" }));
        second.EnsureSuccessStatusCode();
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(firstModel);
        Assert.IsNotNull(secondModel);
        Assert.IsTrue(firstModel.CreatedNew);
        Assert.IsFalse(secondModel.CreatedNew, "A second subscribe to the same plan must reuse the existing subscription.");
        Assert.AreEqual(firstModel.Subscription!.Id, secondModel.Subscription!.Id);
        Assert.AreEqual(1, fake.CreateCustomerCallCount, "The customer must be created only once.");
        Assert.AreEqual(1, fake.CreateSubscriptionCallCount, "A duplicate subscription must not be created.");
    }

    [TestMethod]
    public async Task Subscribe_AllowsDifferentPlans()
    {
        var (factory, fake) = CreateFactory();
        using var client = CreateClient(factory);

        var first = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "eshop-pro" }));
        first.EnsureSuccessStatusCode();

        var second = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "basic-plan" }));
        second.EnsureSuccessStatusCode();
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(secondModel);
        Assert.IsTrue(secondModel.CreatedNew);
        Assert.AreEqual("basic-plan", secondModel.Subscription!.ProductHandle);
        Assert.AreEqual(1, fake.CreateCustomerCallCount, "One customer per user, even across plans.");
        Assert.AreEqual(2, fake.CreateSubscriptionCallCount);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsNotFound_ForUnknownPlan()
    {
        var (factory, fake) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "does-not-exist" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, fake.CreateSubscriptionCallCount);
    }

    [TestMethod]
    public async Task Subscribe_RequiresPlanSelector()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.SendAsync(Authenticated(HttpMethod.Post, "api/subscriptions", new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_RequiresAuthentication()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle = "eshop-pro" }), Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_UsesPlanId_WhenHandleNotGiven()
    {
        var (factory, fake) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planId = 7126958L }));
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(model);
        Assert.IsTrue(model.CreatedNew);
        Assert.AreEqual(1, fake.CreateSubscriptionCallCount);
        Assert.AreEqual("Basic Plan", model.Subscription!.ProductName);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsEmptyForUserWithoutCustomer()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.SendAsync(Authenticated(HttpMethod.Get, "api/my-subscriptions"));
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(0, model.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptions_ReflectsSubscription()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var subscribe = await client.SendAsync(Authenticated(
            HttpMethod.Post, "api/subscriptions", new { planHandle = "eshop-pro" }));
        subscribe.EnsureSuccessStatusCode();

        var response = await client.SendAsync(Authenticated(HttpMethod.Get, "api/my-subscriptions"));
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(1, model.Subscriptions.Count);
        var subscription = model.Subscriptions[0];
        Assert.AreEqual("eshop-pro", subscription.ProductHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DemoUser, subscription.CustomerEmail);
        Assert.IsNotNull(subscription.CurrentPeriodEndsAt);
        Assert.IsNotNull(subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task MySubscriptions_RequiresAuthentication()
    {
        var (factory, _) = CreateFactory();
        using var client = CreateClient(factory);

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}