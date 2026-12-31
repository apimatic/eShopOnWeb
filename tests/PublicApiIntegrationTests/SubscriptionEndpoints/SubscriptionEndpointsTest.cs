using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the real pipeline with the billing system replaced, so no test reaches Maxio.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresBearerToken(string method, string path)
    {
        var response = await Client(new FakeBilling(), token: null)
            .SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndListsTheSubscriptionForItsOwnerOnly()
    {
        var billing = new FakeBilling();
        var shopper = Client(billing, ApiTokenHelper.GetNormalUserToken());

        var first = await shopper.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var second = await shopper.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        StringAssert.Contains(await first.Content.ReadAsStringAsync(), "\"nextBillingDate\":\"2027-02-01");
        StringAssert.Contains(await second.Content.ReadAsStringAsync(), "\"alreadySubscribed\":true");
        Assert.AreEqual(1, billing.Subscriptions.Count);

        var mine = await shopper.GetStringAsync("api/my-subscriptions");
        StringAssert.Contains(mine, "\"planHandle\":\"pro\"");
        var others = await Client(billing, ApiTokenHelper.GetAdminUserToken()).GetStringAsync("api/my-subscriptions");
        StringAssert.Contains(others, "\"subscriptions\":[]");
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await Client(new FakeBilling(), ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task HidesConfigurationDetailWhenBillingIsUnavailable()
    {
        var billing = new FakeBilling { Failure = new BillingConfigurationException("Missing: Maxio:ApiKey") };

        var response = await Client(billing, ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("ApiKey"));
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static HttpClient Client(FakeBilling billing, string? token)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(billing)));

        // https up front: a redirect from http would drop the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private sealed class FakeBilling : IBillingGateway
    {
        private readonly Dictionary<string, BillingCustomer> _customers = new();

        public List<CustomerSubscription> Subscriptions { get; } = new();

        public Exception? Failure { get; init; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Failure is not null
                ? throw Failure
                : Task.FromResult<IReadOnlyList<SubscriptionPlan>>(
                    new[] { new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", false) });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers.GetValueOrDefault(reference));

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers[customer.Reference] = new BillingCustomer(_customers.Count + 1, customer.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(Subscriptions.Where(s => s.CustomerId == customerId).ToList());

        public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(Subscriptions.FirstOrDefault(s => s.Reference == reference));

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string reference,
            CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription
            {
                Id = Subscriptions.Count + 1,
                CustomerId = customerId,
                Reference = reference,
                State = "active",
                PlanHandle = plan.Handle,
                PriceInCents = plan.PriceInCents,
                NextAssessmentAt = new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero)
            };
            Subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
