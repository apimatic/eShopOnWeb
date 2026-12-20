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
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task AllSubscriptionEndpointsRequireJwtAuthentication()
    {
        var client = new TestFactory().CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions", Json(new { planHandle = "eshop-pro" }))).StatusCode);
    }

    [TestMethod]
    public async Task AuthenticatedShopperCanBrowsePlansSubscribeAndListSubscriptions()
    {
        var factory = new TestFactory();
        // Use an HTTPS base address so UseHttpsRedirection doesn't strip the bearer header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost/")
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var plansResponse = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, plansResponse.StatusCode,
            $"auth={client.DefaultRequestHeaders.Authorization} body={await plansResponse.Content.ReadAsStringAsync()}");
        var plans = JsonSerializer.Deserialize<SubscriptionPlansResponse>(
            await plansResponse.Content.ReadAsStringAsync(), JsonOptions())!;
        Assert.AreEqual(1, plans.Plans.Count);
        Assert.AreEqual("eshop-pro", plans.Plans[0].Handle);
        Assert.AreEqual(299m, plans.Plans[0].Price);

        var subscribeResponse = await client.PostAsync("/api/subscriptions", Json(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.Created, subscribeResponse.StatusCode);
        var subscribed = JsonSerializer.Deserialize<SubscribeResponse>(
            await subscribeResponse.Content.ReadAsStringAsync(), JsonOptions())!;
        Assert.IsTrue(subscribed.Created);
        Assert.AreEqual("active", subscribed.Subscription.State);
        Assert.AreEqual(299m, subscribed.Subscription.Price);
        Assert.IsNotNull(subscribed.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", factory.Fake.LastEmail);

        var mineResponse = await client.GetAsync("/api/my-subscriptions");
        mineResponse.EnsureSuccessStatusCode();
        var mine = JsonSerializer.Deserialize<MySubscriptionsResponse>(
            await mineResponse.Content.ReadAsStringAsync(), JsonOptions())!;
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(subscribed.Subscription.Id, mine.Subscriptions[0].Id);
    }

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static JsonSerializerOptions JsonOptions() => new() { PropertyNameCaseInsensitive = true };

    private sealed class TestFactory : WebApplicationFactory<Program>
    {
        public FakeSubscriptionService Fake { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISubscriptionService>();
                services.AddSingleton<ISubscriptionService>(Fake);
            });
        }
    }

    private sealed class FakeSubscriptionService : ISubscriptionService
    {
        public string? LastEmail { get; private set; }

        public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan
                {
                    Handle = "eshop-pro", Name = "Pro Plan", PricePointHandle = "pro-default",
                    Price = 299m, Currency = "USD", Interval = "1", IntervalUnit = "month"
                }
            });

        public Task<SubscriptionResult> SubscribeAsync(string userEmail, string? planHandle, CancellationToken cancellationToken = default)
        {
            LastEmail = userEmail;
            return Task.FromResult(new SubscriptionResult { Created = true, Subscription = Details() });
        }

        public Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(string userEmail, CancellationToken cancellationToken = default)
        {
            LastEmail = userEmail;
            return Task.FromResult<IReadOnlyList<SubscriptionDetails>>(new[] { Details() });
        }

        private static SubscriptionDetails Details() => new()
        {
            Id = 42,
            State = "active",
            PlanHandle = "eshop-pro",
            PlanName = "Pro Plan",
            PricePointHandle = "pro-default",
            Price = 299m,
            Currency = "USD",
            Interval = "1",
            IntervalUnit = "month",
            NextBillingDate = DateTimeOffset.UtcNow.AddMonths(1),
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
