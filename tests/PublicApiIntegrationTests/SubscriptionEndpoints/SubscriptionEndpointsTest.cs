using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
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
/// Exercises routing, authentication and serialization over an in-memory billing system.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient NewClient(Action<IServiceCollection> configure, bool authenticated = true)
    {
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(configure))
            .CreateClient();
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }

    private static HttpClient NewClientWithStubBilling(bool authenticated = true)
    {
        var billing = new StubBillingGateway();
        return NewClient(services => services.AddSingleton<IBillingGateway>(billing), authenticated);
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAuthentication(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await NewClientWithStubBilling(authenticated: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndListsTheSubscription()
    {
        var client = NewClientWithStubBilling();

        var plans = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        Assert.AreEqual(299m, plans.GetProperty("plans")[0].GetProperty("price").GetDecimal());

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("alreadySubscribed").GetBoolean());

        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.String, subscription.GetProperty("nextBillingDate").ValueKind);
    }

    [DataTestMethod]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    public async Task RejectsBadPlan(string planHandle, HttpStatusCode expected)
    {
        var response = await NewClientWithStubBilling()
            .PostAsJsonAsync("api/subscriptions", new { planHandle });

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task RejectsMalformedBody()
    {
        var response = await NewClientWithStubBilling()
            .PostAsync("api/subscriptions", new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsUnavailableWhenBillingIsNotConfigured()
    {
        var client = NewClient(services => services.PostConfigure<MaxioOptions>(options => options.ApiKey = null));

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("ApiKey"));
    }

    private class StubBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();
        private BillingCustomer? _customer;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan
                {
                    Handle = "pro", Name = "Pro", PriceInCents = 29900, Currency = "USD",
                    Interval = 1, IntervalUnit = "month"
                }
            });

        public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customer);

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
        {
            _customer = new BillingCustomer(1, subscriber.Reference);
            return Task.FromResult(_customer);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
            CancellationToken cancellationToken) =>
            Task.FromResult(_subscriptions.FirstOrDefault(s => s.Reference == reference));

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
            string reference, CancellationToken cancellationToken)
        {
            var subscription = new CustomerSubscription
            {
                Id = 1, CustomerId = customerId, State = "active", Reference = reference, PlanHandle = planHandle,
                PriceInCents = 29900, Currency = "USD", NextBillingAt = DateTimeOffset.UtcNow.AddMonths(1)
            };
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
