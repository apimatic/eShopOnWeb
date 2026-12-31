using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task RequiresAToken(string url)
    {
        var response = await Client(new FakeBillingGateway(), token: null).GetAsync(url);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var billing = new FakeBillingGateway();
        var client = Client(billing, ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual(299m, plans!.Plans.Single().Price);

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.AlreadySubscribed);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(299m, subscription.Price);
        Assert.IsNotNull(subscription.NextBillingDate);

        // The customer is linked to the identity in the token, not to anything in the request.
        Assert.AreEqual("demouser@microsoft.com", billing.Customers.Single().Key);
    }

    [TestMethod]
    [DataRow("nope", HttpStatusCode.NotFound)]
    [DataRow("", HttpStatusCode.BadRequest)]
    public async Task RefusesBadPlanHandles(string planHandle, HttpStatusCode expected)
    {
        var client = Client(new FakeBillingGateway(), ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle });

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsAnUnavailableProviderAsBadGateway()
    {
        var client = Client(new FakeBillingGateway { Unavailable = true }, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    private static HttpClient Client(IBillingGateway billing, string? token)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton(billing)));
        // Start on https so that no redirect drops the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private class FakeBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();

        public Dictionary<string, BillingCustomer> Customers { get; } = new();

        public bool Unavailable { get; init; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", false)
            });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
            Unavailable
                ? throw new BillingUnavailableException("Could not reach the billing provider.")
                : Task.FromResult(Customers.GetValueOrDefault(reference));

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default) =>
            Task.FromResult(Customers[subscriber.Reference] = new BillingCustomer(1, subscriber.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult<CustomerSubscription?>(null);

        public Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
        {
            var created = new CustomerSubscription(1, subscription.CustomerId, subscription.PlanHandle, "Pro", 29900, "USD",
                1, "month", "active", DateTimeOffset.UtcNow.AddMonths(1), "remittance", false, DateTimeOffset.UtcNow);
            _subscriptions.Add(created);
            return Task.FromResult(created);
        }
    }
}
