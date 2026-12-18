using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private FakeMaxioBillingClient _fake = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _fake = new FakeMaxioBillingClient();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "test-subdomain"
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMaxioBillingClient>();
                services.AddSingleton<IMaxioBillingClient>(_fake);
            });
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
    }

    [TestMethod]
    public async Task SubscriptionPlansRequiresAuthentication()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsConfiguredProductFamilyPlans()
    {
        var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model!.Plans.Count);
        var pro = model.Plans.Find(plan => plan.Handle == "eshop-pro");
        Assert.IsNotNull(pro);
        Assert.AreEqual(29900, pro!.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("1 month", pro.BillingInterval);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndDoubleClickIsIdempotent()
    {
        var client = CreateAuthenticatedClient();

        var firstResponse = await client.PostAsync("api/subscriptions", PlanRequest("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Created, firstResponse.StatusCode);
        var first = (await firstResponse.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(first);
        Assert.IsTrue(first!.Created);
        Assert.IsFalse(first.AlreadyExisted);
        Assert.IsNotNull(first.Subscription);
        Assert.IsNotNull(first.Customer);
        Assert.AreEqual("active", first.Subscription!.State);
        Assert.AreEqual("eshop-pro", first.Subscription.PlanHandle);
        Assert.AreEqual(29900, first.Subscription.PriceInCents);
        Assert.AreEqual(299m, first.Subscription.Price);
        Assert.IsNotNull(first.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", first.Customer!.Reference);

        var secondResponse = await client.PostAsync("api/subscriptions", PlanRequest("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = (await secondResponse.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(second);
        Assert.IsFalse(second!.Created);
        Assert.IsTrue(second.AlreadyExisted);
        Assert.AreEqual(first.Subscription.Id, second.Subscription!.Id);
        Assert.AreEqual(1, _fake.Customers.Count);
        Assert.AreEqual(1, _fake.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentSubscribeRequestsCreateSingleSubscription()
    {
        var client = CreateAuthenticatedClient();

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", PlanRequest("eshop-pro")),
            client.PostAsync("api/subscriptions", PlanRequest("eshop-pro")));

        foreach (var response in responses)
        {
            Assert.IsTrue(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
        }

        Assert.AreEqual(1, _fake.Customers.Count);
        Assert.AreEqual(1, _fake.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsSubscribedPlan()
    {
        var client = CreateAuthenticatedClient();

        var emptyResponse = await client.GetAsync("api/my-subscriptions");
        emptyResponse.EnsureSuccessStatusCode();
        var empty = (await emptyResponse.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(0, empty!.Subscriptions.Count);
        Assert.IsNull(empty.Customer);

        var subscribeResponse = await client.PostAsync("api/subscriptions", PlanRequest("basic-plan"));
        subscribeResponse.EnsureSuccessStatusCode();
        var subscribed = (await subscribeResponse.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(1, model!.Subscriptions.Count);
        Assert.AreEqual(subscribed!.Subscription!.Id, model.Subscriptions[0].Id);
        Assert.AreEqual("basic-plan", model.Subscriptions[0].PlanHandle);
        Assert.AreEqual(2900, model.Subscriptions[0].PriceInCents);
    }

    [TestMethod]
    public async Task UnknownPlanReturnsNotFound()
    {
        var client = CreateAuthenticatedClient();

        var response = await client.PostAsync("api/subscriptions", PlanRequest("does-not-exist"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _fake.Subscriptions.Count);
    }

    private HttpClient CreateAuthenticatedClient()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent PlanRequest(string planHandle)
    {
        var json = JsonSerializer.Serialize(new { planHandle });
        return new StringContent(json, Encoding.UTF8, "application/json");
    }
}
