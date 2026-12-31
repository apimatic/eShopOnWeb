using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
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
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises routing, authentication and response shapes against a stand-in billing system.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private sealed class StubBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();
        private long? _customerId;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false)
            });

        public Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromResult(_customerId);

        public Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            _customerId = 1;
            return Task.FromResult(1L);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(10, reference, "active", planHandle, "Pro", 29900, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), null, false, "remittance", 29900, DateTimeOffset.UtcNow);
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }

    private static HttpClient CreateClient(bool authenticated = true)
    {
        var gateway = new StubBillingGateway();
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<IBillingGateway>(gateway)))
            // Start on HTTPS: the client drops the Authorization header if it has to follow a redirect.
            .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = CreateClient(authenticated: false);

        var responses = new[]
        {
            await client.GetAsync("api/subscription-plans"),
            await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}""")),
            await client.GetAsync("api/my-subscriptions")
        };

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Unauthorized));
    }

    [TestMethod]
    public async Task SubscribesOnceAndListsTheSubscription()
    {
        var client = CreateClient();

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.AlreadySubscribed);
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await CreateClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }
}
