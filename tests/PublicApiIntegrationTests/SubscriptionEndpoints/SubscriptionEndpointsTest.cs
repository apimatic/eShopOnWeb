using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Endpoint-level tests for the subscription endpoints. The Maxio-backed
/// ISubscriptionBillingService is replaced with an in-memory fake so no network calls
/// are made; MaxioClient/MaxioSubscriptionBillingService themselves are covered by
/// MaxioClientTests and MaxioSubscriptionBillingServiceTests.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest : IDisposable
{
    public void Dispose() => _factory.Dispose();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly FakeSubscriptionBillingService _fake;

    public SubscriptionEndpointsTest()
    {
        _fake = new FakeSubscriptionBillingService();
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                // Bind http-only: with no https address bound, UseHttpsRedirection skips
                // the redirect, so the Authorization header survives to the endpoint.
                builder.UseSetting("urls", "http://localhost:0");
                builder.ConfigureTestServices(services =>
                {
                    services.AddScoped<ISubscriptionBillingService>(_ => _fake);
                });
            });
    }

    [TestMethod]
    public async Task SubscriptionPlans_RequireAuthentication()
    {
        var client = CreateClient();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnPlansForAuthenticatedUser()
    {
        var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<ListSubscriptionPlansResponse>();

        Assert.IsNotNull(body);
        Assert.AreEqual(2, body!.SubscriptionPlans.Count);
        Assert.AreEqual("eshop-pro", body.SubscriptionPlans[0].Handle);
        Assert.AreEqual(29900, body.SubscriptionPlans[0].PriceInCents);
        Assert.AreEqual("basic-plan", body.SubscriptionPlans[1].Handle);
    }

    [TestMethod]
    public async Task CreateSubscription_ReturnsCreatedWithSubscriptionDetails()
    {
        var client = CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();

        Assert.IsNotNull(body);
        Assert.IsTrue(body!.WasNewlyCreated);
        Assert.AreEqual(95841995, body.Subscription.Id);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.AreEqual("eshop-pro", body.Subscription.PlanHandle);
        Assert.AreEqual(29900, body.Subscription.PriceInCents);
        Assert.IsNotNull(body.Subscription.NextBillingAt);

        // Identity comes from the JWT; the fake records what the endpoint passed through.
        var call = _fake.SubscribeCalls.Single();
        Assert.AreEqual("demouser@microsoft.com", call.Username);
        Assert.AreEqual("eshop-pro", call.PlanHandle);
    }

    [TestMethod]
    public async Task CreateSubscription_IsIdempotent_ReturnsExistingSubscription()
    {
        _fake.ExistingSubscriptionForPro = BuildSubscription(95841995, "active");
        var client = CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(body!.WasNewlyCreated);
        Assert.AreEqual(95841995, body.Subscription.Id);
    }

    [TestMethod]
    public async Task CreateSubscription_ReturnsNotFound_ForUnknownPlan()
    {
        var client = CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsCallerSubscriptions()
    {
        _fake.CustomerSubscriptions["demouser@microsoft.com"] = new List<MaxioSubscription>
        {
            BuildSubscription(95841995, "active")
        };
        var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<MySubscriptionsResponse>();

        Assert.IsNotNull(body);
        var subscription = body!.Subscriptions.Single();
        Assert.AreEqual(95841995, subscription.Id);
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual("USD", subscription.Currency);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsEmpty_ForUserWithoutSubscriptions()
    {
        var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<MySubscriptionsResponse>();

        Assert.IsNotNull(body);
        Assert.AreEqual(0, body!.Subscriptions.Count);
    }

    private HttpClient CreateClient() => _factory.CreateClient();

    private HttpClient CreateAuthenticatedClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static MaxioSubscription BuildSubscription(long id, string state) => new()
    {
        Id = id,
        State = state,
        Currency = "USD",
        ProductPriceInCents = 29900,
        NextAssessmentAt = new DateTimeOffset(2027, 1, 22, 10, 14, 53, TimeSpan.Zero),
        CurrentPeriodStartedAt = new DateTimeOffset(2026, 12, 22, 10, 14, 53, TimeSpan.Zero),
        Product = new MaxioProduct
        {
            Id = 7130999,
            Handle = "eshop-pro",
            Name = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        }
    };

    private sealed class FakeSubscriptionBillingService : ISubscriptionBillingService
    {
        public List<SubscribeRequest> SubscribeCalls { get; } = new();

        public MaxioSubscription? ExistingSubscriptionForPro { get; set; }

        public Dictionary<string, List<MaxioSubscription>> CustomerSubscriptions { get; } = new();

        public Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MaxioPlan> plans = new List<MaxioPlan>
            {
                new(7130999, "eshop-pro", "Pro Plan", null, 29900, 1, "month", false, false),
                new(7131000, "basic-plan", "Basic Plan", null, 2900, 1, "month", false, false)
            };
            return Task.FromResult(plans);
        }

        public Task<SubscribeOutcome> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
        {
            SubscribeCalls.Add(request);

            if (request.PlanHandle != "eshop-pro")
            {
                throw new MaxioPlanNotFoundException(request.PlanHandle);
            }

            if (ExistingSubscriptionForPro is not null)
            {
                return Task.FromResult(new SubscribeOutcome(ExistingSubscriptionForPro, WasNewlyCreated: false));
            }

            var created = BuildSubscription(95841995, "active");
            return Task.FromResult(new SubscribeOutcome(created, WasNewlyCreated: true));
        }

        public Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string username, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MaxioSubscription> subscriptions =
                CustomerSubscriptions.TryGetValue(username, out var list) ? list : new List<MaxioSubscription>();
            return Task.FromResult(subscriptions);
        }
    }
}