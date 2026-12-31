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
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises routing, authentication and payloads against a stand-in billing system.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient CreateClient(string? token)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBillingGateway>();
                services.AddSingleton<IBillingGateway, StubBillingGateway>();
            }));

        // https from the start: an HTTPS redirect would drop the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        };

        var response = await CreateClient(token: null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(299m, plans!.Plans.Single().Price);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.AlreadySubscribed);
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
    }

    [DataTestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{oops", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private sealed class StubBillingGateway : IBillingGateway
    {
        private readonly List<BillingCustomer> _customers = new();
        private readonly List<CustomerSubscription> _subscriptions = new();

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false)
            });

        public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
            CancellationToken cancellationToken) =>
            Task.FromResult(_customers.FirstOrDefault(c => c.Reference == reference));

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
            CancellationToken cancellationToken)
        {
            _customers.Add(new BillingCustomer(_customers.Count + 1, customer.Reference));
            return Task.FromResult(_customers[^1]);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
            string reference, CancellationToken cancellationToken)
        {
            _subscriptions.Add(new CustomerSubscription(1, reference, planHandle, "Pro", 29900, "USD", 1, "month",
                "active", DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow));
            return Task.FromResult(_subscriptions[^1]);
        }
    }
}
