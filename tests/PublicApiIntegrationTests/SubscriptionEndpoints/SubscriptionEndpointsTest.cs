using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PublicApiIntegrationTests;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task SubscriptionEndpoints_RequireJwtAuthentication()
    {
        using var factory = new SubscriptionFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost/")
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions", JsonBody("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task GetPlans_ReturnsPlansFromBillingService()
    {
        using var factory = new SubscriptionFactory();
        using var client = AuthorizedClient(factory);

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plans = json.RootElement.GetProperty("subscriptionPlans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("pro", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(29900, plans[0].GetProperty("priceInCents").GetInt32());
    }

    [TestMethod]
    public async Task PostSubscription_IsIdempotentAndReflectedInMySubscriptions()
    {
        using var factory = new SubscriptionFactory();
        using var client = AuthorizedClient(factory);

        var first = await client.PostAsync("/api/subscriptions", JsonBody("{\"planHandle\":\"pro\"}"));
        var second = await client.PostAsync("/api/subscriptions", JsonBody("{\"planHandle\":\"pro\"}"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondJson = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var firstId = firstJson.RootElement.GetProperty("subscription").GetProperty("id").GetInt64();
        Assert.AreEqual(firstId, secondJson.RootElement.GetProperty("subscription").GetProperty("id").GetInt64());
        Assert.AreEqual("active", firstJson.RootElement.GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(299m, firstJson.RootElement.GetProperty("subscription").GetProperty("price").GetDecimal());

        var mine = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
        using var mineJson = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        var subscriptions = mineJson.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, subscriptions.GetArrayLength());
        Assert.AreEqual(firstId, subscriptions[0].GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task PostSubscription_WithUnknownPlan_ReturnsNotFound()
    {
        using var factory = new SubscriptionFactory();
        using var client = AuthorizedClient(factory);

        var response = await client.PostAsync("/api/subscriptions", JsonBody("{\"planHandle\":\"missing\"}"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static HttpClient AuthorizedClient(WebApplicationFactory<Program> factory)
    {
        // Use https up front: the app redirects http -> https, and HttpClient drops the
        // Authorization header when following that redirect.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost/")
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private sealed class SubscriptionFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("UseOnlyInMemoryDatabase", "true");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "test-site",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));
            builder.ConfigureServices(services =>
                services.AddSingleton<ISubscriptionBillingService, StubBillingService>());
        }
    }

    private sealed class StubBillingService : ISubscriptionBillingService
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, SubscriptionDetails> _subscriptions = new();

        public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan
                {
                    Id = 1,
                    Handle = "pro",
                    Name = "Pro",
                    PriceInCents = 29900,
                    Interval = 1,
                    IntervalUnit = "month"
                }
            });

        public Task<SubscriptionDetails> SubscribeAsync(
            string userIdentifier,
            string email,
            string planHandle,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(planHandle, "pro", StringComparison.OrdinalIgnoreCase))
            {
                throw new SubscriptionPlanNotFoundException($"No plan '{planHandle}'.");
            }

            lock (_sync)
            {
                var key = userIdentifier + "|" + planHandle;
                if (!_subscriptions.TryGetValue(key, out var subscription))
                {
                    subscription = new SubscriptionDetails
                    {
                        Id = 1000 + _subscriptions.Count,
                        Reference = "stub-reference",
                        State = "active",
                        PlanHandle = "pro",
                        PlanName = "Pro",
                        PriceInCents = 29900,
                        Interval = 1,
                        IntervalUnit = "month",
                        NextBillingDate = DateTimeOffset.UtcNow.AddMonths(1),
                        CustomerId = 42
                    };
                    _subscriptions.Add(key, subscription);
                }

                return Task.FromResult(subscription);
            }
        }

        public Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
            string userIdentifier,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult<IReadOnlyList<SubscriptionDetails>>(_subscriptions
                    .Where(p => p.Key.StartsWith(userIdentifier + "|", StringComparison.Ordinal))
                    .Select(p => p.Value)
                    .ToList());
            }
        }
    }
}
