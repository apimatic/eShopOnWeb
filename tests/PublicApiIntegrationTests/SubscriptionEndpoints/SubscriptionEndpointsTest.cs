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
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The HTTP surface, with the billing system replaced so no test reaches a real site.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private sealed class StubBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();
        private BillingCustomer? _customer;

        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Failure is not null
                ? Task.FromException<IReadOnlyList<SubscriptionPlan>>(Failure)
                : Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
                {
                    new SubscriptionPlan
                    {
                        Handle = "pro", Name = "Pro", PriceInCents = 29900, Interval = 1, IntervalUnit = "month"
                    }
                });

        public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
            CancellationToken cancellationToken) => Task.FromResult(_customer);

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken) =>
            Task.FromResult(_customer = new BillingCustomer(1, subscriber.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
            CancellationToken cancellationToken) =>
            Task.FromResult(_subscriptions.FirstOrDefault(s => s.Reference == reference));

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
            string reference, CancellationToken cancellationToken)
        {
            var created = new CustomerSubscription
            {
                Id = 42, CustomerId = customerId, PlanHandle = planHandle, PlanName = "Pro", PriceInCents = 29900,
                State = "active", Reference = reference, NextAssessmentAt = DateTimeOffset.UtcNow.AddMonths(1)
            };
            _subscriptions.Add(created);
            return Task.FromResult(created);
        }
    }

    private static HttpClient NewClient(StubBillingGateway billing, bool signedIn = true)
    {
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<IBillingGateway>(billing)))
            .CreateClient();
        if (signedIn)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = NewClient(new StubBillingGateway(), signedIn: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItOnTheAccount()
    {
        var client = NewClient(new StubBillingGateway());

        var plans = await ReadAsync(await client.GetAsync("api/subscription-plans"));
        Assert.AreEqual(299m, plans.GetProperty("plans")[0].GetProperty("price").GetDecimal());

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());

        var mine = (await ReadAsync(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.String, mine[0].GetProperty("nextBillingAt").ValueKind);
    }

    [TestMethod]
    public async Task ValidatesThePlan()
    {
        var client = NewClient(new StubBillingGateway());

        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope" })).StatusCode);
    }

    [TestMethod]
    public async Task MapsBillingFailuresToStatusCodes()
    {
        var billing = new StubBillingGateway
        {
            Failure = new BillingUnavailableException("busy", retryAfter: TimeSpan.FromSeconds(30))
        };
        var client = NewClient(billing);

        var busy = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(30), busy.Headers.RetryAfter?.Delta);

        billing.Failure = new BillingConfigurationException("Missing: Maxio:ApiKey.");
        var unconfigured = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unconfigured.StatusCode);
        Assert.IsFalse((await unconfigured.Content.ReadAsStringAsync()).Contains("ApiKey"));
    }
}
