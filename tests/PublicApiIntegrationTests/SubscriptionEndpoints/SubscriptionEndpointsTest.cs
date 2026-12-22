using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio-backed billing service, so the endpoint contract
/// (auth, routing, status codes, idempotent responses) can be verified without network
/// access to a Maxio site.
/// </summary>
public class StubSubscriptionBillingService : ISubscriptionBillingService
{
    public ConcurrentDictionary<string, SubscriptionInfo> Subscriptions { get; } = new();
    public int SubscribeCallCount;

    private static readonly SubscriptionPlanInfo ProPlan = new()
    {
        Id = 7130995,
        Handle = "eshop-pro",
        Name = "Pro Plan",
        Price = 299.00m,
        CurrencyCode = null,
        IntervalUnit = "month",
        IntervalCount = 1,
        ProductFamilyHandle = "eshop-subscribe"
    };

    private static readonly SubscriptionPlanInfo BasicPlan = new()
    {
        Id = 7130996,
        Handle = "basic-plan",
        Name = "Basic Plan",
        Price = 29.00m,
        IntervalUnit = "month",
        IntervalCount = 1,
        ProductFamilyHandle = "eshop-subscribe"
    };

    public Task<IReadOnlyList<SubscriptionPlanInfo>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SubscriptionPlanInfo>>(new[] { ProPlan, BasicPlan });

    public Task<SubscriptionInfo> SubscribeAsync(string userKey, long? planId = null, string? planHandle = null, CancellationToken cancellationToken = default)
    {
        SubscribeCallCount++;

        var handle = planHandle ?? (planId == ProPlan.Id ? "eshop-pro" : planId == BasicPlan.Id ? "basic-plan" : null);
        if (handle is null)
        {
            throw new SubscriptionPlanNotFoundException(planId?.ToString() ?? "(null)");
        }

        var key = $"{userKey}|{handle}";
        if (Subscriptions.TryGetValue(key, out var existing))
        {
            // Idempotent: the real service returns the pre-existing live subscription.
            return Task.FromResult(existing);
        }

        var plan = handle == "eshop-pro" ? ProPlan : BasicPlan;
        var created = new SubscriptionInfo
        {
            Id = 1000 + Subscriptions.Count,
            State = "active",
            CustomerId = 555,
            PlanId = plan.Id,
            PlanHandle = plan.Handle,
            PlanName = plan.Name,
            Price = plan.Price,
            CurrencyCode = "USD",
            IntervalUnit = plan.IntervalUnit,
            CreatedAt = DateTime.UtcNow,
            NextBillingDate = DateTime.UtcNow.AddMonths(1)
        };
        Subscriptions[key] = created;
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SubscriptionInfo>>(
            Subscriptions.Where(kvp => kvp.Key.StartsWith(userKey + "|")).Select(kvp => kvp.Value).ToList());
}

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly WebApplicationFactory<Microsoft.eShopWeb.PublicApi.Program> _factory =
        new WebApplicationFactory<Microsoft.eShopWeb.PublicApi.Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddScoped<ISubscriptionBillingService, StubSubscriptionBillingService>();
                });
            });

    private static HttpRequestMessage WithUser(HttpRequestMessage request, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [TestMethod]
    public async Task ListSubscriptionPlans_RequiresAuthentication()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListSubscriptionPlans_ReturnsConfiguredPlans()
    {
        var client = _factory.CreateClient();
        var response = await WithUser(client.GetAsync("api/subscription-plans"), ApiTokenHelper.GetNormalUserToken());
        response.EnsureSuccessStatusCode();

        var model = await response.Content.ReadFromJsonAsync<ListSubscriptionPlansResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.SubscriptionPlans.Count);
        Assert.AreEqual("eshop-pro", model.SubscriptionPlans.First(p => p.Name == "Pro Plan").Handle);
        Assert.AreEqual(299.00m, model.SubscriptionPlans.First(p => p.Name == "Pro Plan").Price);
    }

    [TestMethod]
    public async Task CreateSubscription_RequiresAuthentication()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_RequiresPlanIdentifier()
    {
        var client = _factory.CreateClient();
        var response = await WithUser(
            new HttpRequestMessage(HttpMethod.Post, "api/subscriptions")
            {
                Content = JsonContent.Create(new { })
            },
            ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_ReturnsNotFound_ForUnknownPlan()
    {
        var client = _factory.CreateClient();
        var response = await WithUser(
            new HttpRequestMessage(HttpMethod.Post, "api/subscriptions")
            {
                Content = JsonContent.Create(new { planHandle = "no-such-plan" })
            },
            ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_IsIdempotent_AndVisibleInMySubscriptions()
    {
        var client = _factory.CreateClient();
        var token = ApiTokenHelper.GetNormalUserToken();

        var first = await WithUser(
            new HttpRequestMessage(HttpMethod.Post, "api/subscriptions")
            {
                Content = JsonContent.Create(new { planHandle = "eshop-pro" })
            },
            token);
        first.EnsureSuccessStatusCode();
        var firstModel = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsNotNull(firstModel);
        Assert.AreEqual("eshop-pro", firstModel.Subscription.PlanHandle);
        Assert.AreEqual("active", firstModel.Subscription.State);
        Assert.AreEqual(299.00m, firstModel.Subscription.Price);
        Assert.IsNotNull(firstModel.Subscription.NextBillingDate);

        // Double-click: same plan again must not create a second subscription.
        var second = await WithUser(
            new HttpRequestMessage(HttpMethod.Post, "api/subscriptions")
            {
                Content = JsonContent.Create(new { planHandle = "eshop-pro" })
            },
            token);
        second.EnsureSuccessStatusCode();
        var secondModel = await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsNotNull(secondModel);
        Assert.AreEqual(firstModel.Subscription.Id, secondModel.Subscription.Id);

        var mine = await WithUser(client.GetAsync("api/my-subscriptions"), token);
        mine.EnsureSuccessStatusCode();
        var mineModel = await mine.Content.ReadFromJsonAsync<ListMySubscriptionsResponse>();
        Assert.IsNotNull(mineModel);
        Assert.AreEqual(1, mineModel.Subscriptions.Count);
        Assert.AreEqual(firstModel.Subscription.Id, mineModel.Subscriptions[0].Id);
        Assert.AreEqual("eshop-pro", mineModel.Subscriptions[0].PlanHandle);
    }

    [TestMethod]
    public async Task ListMySubscriptions_RequiresAuthentication()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}