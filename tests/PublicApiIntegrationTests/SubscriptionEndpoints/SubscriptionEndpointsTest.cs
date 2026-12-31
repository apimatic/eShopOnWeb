using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The billing system is replaced, so these tests need no credentials and never leave the machine.
    private static HttpClient NewClient(StubBillingGateway billing, string? token)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IBillingGateway>();
            services.AddSingleton<IBillingGateway>(billing);
        }));

        var client = factory.CreateClient();
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Body("{\"planHandle\":\"pro\"}");

        var response = await NewClient(new StubBillingGateway(), token: null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsTheSubscription()
    {
        var billing = new StubBillingGateway();
        var client = NewClient(billing, ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"pro\"}"));
        var second = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"pro\"}"));
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Json);

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", billing.CustomerReference);
    }

    [DataTestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string json, HttpStatusCode expected)
    {
        var client = NewClient(new StubBillingGateway(), ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body(json));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task IgnoresAnIdentityInTheBody()
    {
        var billing = new StubBillingGateway();
        var client = NewClient(billing, ApiTokenHelper.GetNormalUserToken());

        await client.PostAsync("api/subscriptions",
            Body("{\"planHandle\":\"pro\",\"subscriber\":{\"reference\":\"admin@microsoft.com\"}}"));

        Assert.AreEqual("demouser@microsoft.com", billing.CustomerReference);
    }

    private sealed class StubBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();

        public string? CustomerReference { get; private set; }

        public string CatalogHandle => "family";

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro Plan", null, 29900, "USD", 1, "month", false)
            });

        public Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult<long?>(reference == CustomerReference ? 1 : null);

        public Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            CustomerReference = subscriber.Reference;
            return Task.FromResult(1L);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_subscriptions.SingleOrDefault(s => s.Reference == reference));

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
            CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(2, customerId, reference, planHandle, "Pro Plan", CatalogHandle,
                "active", 29900, "USD", 1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow);
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
