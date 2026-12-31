using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the endpoints through the real pipeline with an in-memory billing system, so no Maxio site is needed.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBillingGateway _billing = new();

    private HttpClient CreateClient(string? token)
    {
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBillingGateway>();
                services.AddSingleton<IBillingGateway>(_billing);
            }))
            .CreateClient();
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.IsNotNull(subscription.GetProperty("nextBillingAt").GetString());
        Assert.AreEqual("eshoponweb:demouser@microsoft.com", _billing.Customers.Single().Reference);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = await ReadAsync(await client.GetAsync("api/subscription-plans"));

        Assert.AreEqual("pro", plans.GetProperty("plans")[0].GetProperty("handle").GetString());
    }

    [TestMethod]
    public async Task ReportsUnknownPlansAndMissingInput()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
    }

    [TestMethod]
    public async Task ReportsABillingOutageAsServiceUnavailable()
    {
        _billing.Failure = new BillingException(BillingFailure.Unavailable, "down");
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed class FakeBillingGateway : IBillingGateway
    {
        public List<BillingCustomer> Customers { get; } = new();
        private readonly List<ShopperSubscription> _subscriptions = new();

        public BillingException? Failure { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Answer<IReadOnlyList<SubscriptionPlan>>(new[] { new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false) });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
            Answer(Customers.SingleOrDefault(c => c.Reference == reference));

        public Task<BillingCustomer> CreateCustomerAsync(Shopper shopper, CancellationToken cancellationToken = default)
        {
            var customer = new BillingCustomer(Customers.Count + 1, shopper.Reference);
            Customers.Add(customer);
            return Answer(customer);
        }

        public Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default) =>
            Answer<IReadOnlyList<ShopperSubscription>>(_subscriptions.Where(s => s.CustomerId == customerId).ToList());

        public Task<ShopperSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
            Answer(_subscriptions.SingleOrDefault(s => s.Reference == reference));

        public Task<ShopperSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
        {
            var created = new ShopperSubscription(_subscriptions.Count + 1, subscription.Reference, subscription.CustomerId,
                subscription.PlanHandle, "Pro", 29900, "USD", 1, "month", "active",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false, "remittance");
            _subscriptions.Add(created);
            return Answer(created);
        }

        private Task<T> Answer<T>(T value) => Failure is null ? Task.FromResult(value) : Task.FromException<T>(Failure);
    }
}
