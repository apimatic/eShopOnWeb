using System;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    [TestMethod]
    public async Task SubscriptionPlans_requires_authentication()
    {
        var fake = new FakeBillingService();
        using var factory = CreateFactory(fake);
        using var client = CreateClient(factory);

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_returns_plans_for_authenticated_user()
    {
        var fake = new FakeBillingService
        {
            PlanListResult = new SubscriptionPlanListResult(
                new[]
                {
                    new SubscriptionPlanInfo(
                        "eshop-pro", "Pro Plan", "Pro plan", 29900, 299m, 1, "month",
                        null, null, null, null, null, false, false)
                },
                true)
        };
        using var factory = CreateFactory(fake);
        using var client = CreateClient(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await DeserializeAsync<SubscriptionPlanListResponse>(response);
        Assert.AreEqual(1, model.Plans.Count);
        Assert.AreEqual("eshop-pro", model.Plans[0].Handle);
        Assert.AreEqual(29900, model.Plans[0].PriceInCents);
        Assert.IsTrue(model.IsTruncated);
    }

    [TestMethod]
    public async Task Subscribe_requires_authentication()
    {
        var fake = new FakeBillingService();
        using var factory = CreateFactory(fake);
        using var client = CreateClient(factory);

        var response = await client.PostAsync("/api/subscriptions",
            new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_uses_token_identity_and_plan_handle()
    {
        var fake = new FakeBillingService
        {
            SubscribeResult = new SubscribeResult(SampleSubscription(), true)
        };
        using var factory = CreateFactory(fake);
        using var client = CreateClient(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("/api/subscriptions",
            new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("demouser@microsoft.com", fake.LastUserName);
        Assert.AreEqual("eshop-pro", fake.LastPlanHandle);

        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);
        Assert.IsTrue(model.Created);
        Assert.AreEqual(777, model.Subscription.Id);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsNotNull(model.Subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task Subscribe_returns_ok_for_existing_subscription()
    {
        var fake = new FakeBillingService
        {
            SubscribeResult = new SubscribeResult(SampleSubscription(), false)
        };
        using var factory = CreateFactory(fake);
        using var client = CreateClient(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("/api/subscriptions",
            new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);
        Assert.IsFalse(model.Created);
        Assert.AreEqual(777, model.Subscription.Id);
    }

    [TestMethod]
    public async Task MySubscriptions_uses_token_identity()
    {
        var fake = new FakeBillingService
        {
            MySubscriptionsResult = new SubscriptionListResult(new[] { SampleSubscription() }, false)
        };
        using var factory = CreateFactory(fake);
        using var client = CreateClient(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("demouser@microsoft.com", fake.LastUserName);
        var model = await DeserializeAsync<MySubscriptionsResponse>(response);
        Assert.AreEqual(1, model.Subscriptions.Count);
        Assert.AreEqual(777, model.Subscriptions[0].Id);
        Assert.IsFalse(model.IsTruncated);
    }

    private static SubscriptionInfo SampleSubscription()
    {
        return new SubscriptionInfo(
            777,
            "eshop-sub:demouser@microsoft.com",
            555,
            "eshop-pro",
            "Pro Plan",
            29900,
            299m,
            "active",
            new DateTimeOffset(2027, 1, 18, 3, 59, 44, TimeSpan.FromHours(5)),
            new DateTimeOffset(2027, 1, 18, 3, 59, 44, TimeSpan.FromHours(5)),
            new DateTimeOffset(2026, 12, 18, 3, 59, 45, TimeSpan.FromHours(5)),
            new DateTimeOffset(2026, 12, 18, 3, 59, 44, TimeSpan.FromHours(5)),
            null,
            "remittance");
    }

    private static WebApplicationFactory<Program> CreateFactory(ISubscriptionBillingService fake)
    {
        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Maxio:ApiKey", "test-api-key");
                builder.UseSetting("Maxio:Subdomain", "test-site");
                builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ISubscriptionBillingService>();
                    services.AddSingleton(fake);
                });
            });
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory, string? token = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        var model = JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        Assert.IsNotNull(model);
        return model!;
    }

    private sealed class FakeBillingService : ISubscriptionBillingService
    {
        public SubscriptionPlanListResult PlanListResult { get; set; } =
            new(Array.Empty<SubscriptionPlanInfo>(), false);

        public SubscribeResult SubscribeResult { get; set; } =
            new(new SubscriptionInfo(null, null, null, null, null, null, null, null, null, null, null, null, null, null), false);

        public SubscriptionListResult MySubscriptionsResult { get; set; } =
            new(Array.Empty<SubscriptionInfo>(), false);

        public string? LastUserName { get; private set; }
        public string? LastPlanHandle { get; private set; }

        public Task<SubscriptionPlanListResult> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken)
        {
            return Task.FromResult(PlanListResult);
        }

        public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, Guid correlationId, CancellationToken cancellationToken)
        {
            LastUserName = userName;
            LastPlanHandle = planHandle;
            return Task.FromResult(SubscribeResult);
        }

        public Task<SubscriptionListResult> ListMySubscriptionsAsync(string userName, Guid correlationId, CancellationToken cancellationToken)
        {
            LastUserName = userName;
            return Task.FromResult(MySubscriptionsResult);
        }
    }
}
