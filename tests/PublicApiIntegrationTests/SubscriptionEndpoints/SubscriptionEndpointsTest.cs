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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    // The billing system is replaced, so these tests never call Maxio.
    private static HttpClient CreateClient(bool authenticated = true)
    {
        var billing = new StubBillingGateway();
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<ISubscriptionBillingGateway>(billing)))
            .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Body("""{"planHandle":"pro"}""");

        var response = await CreateClient(authenticated: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndListsTheSubscription()
    {
        var client = CreateClient();

        var created = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var repeated = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var mine = (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!;

        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        var subscription = (await created.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
        Assert.AreEqual(subscription.Id, mine.Subscriptions.Single().Id);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""not json""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await CreateClient().PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private class StubBillingGateway : ISubscriptionBillingGateway
    {
        private static readonly SubscriptionPlan Pro = new("pro", "Pro", null, 29900, "USD", 1, "month", false);
        private readonly List<CustomerSubscription> _subscriptions = new();
        private BillingCustomer? _customer;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { Pro });

        public Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken) =>
            Task.FromResult(planHandle == Pro.Handle ? Pro : null);

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customer);

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken) =>
            Task.FromResult(_customer = new BillingCustomer(1, subscriber.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
            string subscriptionReference, CancellationToken cancellationToken)
        {
            var subscription = new CustomerSubscription(10, "active", Pro.Handle, Pro.Name, Pro.PriceInCents,
                Pro.Currency, 1, "month", DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1),
                DateTimeOffset.UtcNow, false, subscriptionReference);
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
