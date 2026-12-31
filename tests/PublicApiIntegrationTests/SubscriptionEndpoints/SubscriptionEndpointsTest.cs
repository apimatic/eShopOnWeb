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
    // The billing gateway is replaced, so these tests never reach Maxio, whatever is configured on the machine.
    private readonly FakeBillingGateway _billing = new();

    private HttpClient NewClient(bool signedIn = true)
    {
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(
                services => services.AddSingleton<IBillingGateway>(_billing)))
            // https from the start: a redirect from http would drop the Authorization header.
            .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        if (signedIn)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "pro" });

        var response = await NewClient(signedIn: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient();

        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(299.00m, plans!.Plans.Single().Price);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.AlreadySubscribed);
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
        // The billing customer is keyed on the signed-in user.
        Assert.AreEqual("demouser@microsoft.com", _billing.CustomerReference);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""not json""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"unknown"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await NewClient().PostAsync("api/subscriptions",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow(BillingError.Unavailable, HttpStatusCode.BadGateway)]
    [DataRow(BillingError.Misconfigured, HttpStatusCode.ServiceUnavailable)]
    [DataRow(BillingError.RateLimited, HttpStatusCode.ServiceUnavailable)]
    public async Task ReportsBillingFailures(BillingError error, HttpStatusCode expected)
    {
        _billing.Failure = new BillingException(error, "billing failed");

        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
    }

    private sealed class FakeBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();

        public string? CustomerReference { get; private set; }

        public BillingException? Failure { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Failure is not null
                ? throw Failure
                : Task.FromResult<IReadOnlyList<SubscriptionPlan>>(
                    new[] { new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", false) });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromResult(CustomerReference == reference ? new BillingCustomer(1, reference) : null);

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            CustomerReference = subscriber.Reference;
            return Task.FromResult(new BillingCustomer(1, subscriber.Reference));
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
            string deduplicationToken, CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(10, planHandle, "Pro", 29900, "USD", 1, "month", "active",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false, "remittance");
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
