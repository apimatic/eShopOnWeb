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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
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
    private static readonly FakeSubscriptionService FakeService = new();
    private static readonly WebApplicationFactory<Program> Factory = new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISubscriptionService>();
                services.AddSingleton<ISubscriptionService>(FakeService);
            });
        });

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [TestInitialize]
    public void ResetFake()
    {
        FakeService.Reset();
    }

    [TestMethod]
    public async Task SubscriptionPlansRequiresAuthentication()
    {
        var client = Factory.CreateClient();

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlansReturnsPlansFromService()
    {
        FakeService.Plans = new List<SubscriptionPlan>
        {
            new()
            {
                Id = 1,
                Handle = "eshop-pro",
                Name = "Pro Plan",
                PriceInCents = 29900,
                Interval = 1,
                IntervalUnit = "month",
                RequireCreditCard = false
            }
        };
        var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("/api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = await DeserializeAsync<ListSubscriptionPlansResponse>(response);

        var plan = AssertPlan(model.Plans.Single());
        Assert.AreEqual("eshop-pro", plan.Handle);
        Assert.AreEqual(29900, plan.PriceInCents);
        Assert.AreEqual(299m, plan.Price);
    }

    [TestMethod]
    public async Task CreateSubscriptionReturnsCreatedSubscription()
    {
        FakeService.SubscribeResult = new SubscribeResult
        {
            Created = true,
            Subscription = BuildSubscription("eshop-pro", 29900)
        };
        var client = CreateAuthenticatedClient();
        var content = JsonContent(new { planHandle = "eshop-pro" });

        var response = await client.PostAsync("/api/subscriptions", content);
        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.IsTrue(model.Created);
        Assert.AreEqual(123, model.Subscription.Id);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsNotNull(model.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", FakeService.LastUserName);
        Assert.AreEqual("eshop-pro", FakeService.LastPlanHandle);
    }

    [TestMethod]
    public async Task CreateSubscriptionReturnsOkForIdempotentReplay()
    {
        FakeService.SubscribeResult = new SubscribeResult
        {
            Created = false,
            Subscription = BuildSubscription("eshop-pro", 29900)
        };
        var client = CreateAuthenticatedClient();
        var content = JsonContent(new { planHandle = "eshop-pro" });

        var response = await client.PostAsync("/api/subscriptions", content);
        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse(model.Created);
        Assert.AreEqual(123, model.Subscription.Id);
    }

    [TestMethod]
    public async Task CreateSubscriptionRequiresPlanHandle()
    {
        var client = CreateAuthenticatedClient();
        var content = JsonContent(new { });

        var response = await client.PostAsync("/api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscriptionReturnsNotFoundForUnknownPlan()
    {
        FakeService.SubscribeException = new SubscriptionPlanNotFoundException("missing");
        var client = CreateAuthenticatedClient();
        var content = JsonContent(new { planHandle = "missing" });

        var response = await client.PostAsync("/api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsCurrentUsersSubscriptions()
    {
        FakeService.Subscriptions = new List<SubscriptionInfo>
        {
            BuildSubscription("eshop-pro", 29900),
            BuildSubscription("basic-plan", 2900)
        };
        var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("/api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = await DeserializeAsync<ListMySubscriptionsResponse>(response);

        Assert.AreEqual(2, model.Subscriptions.Count);
        Assert.AreEqual("demouser@microsoft.com", FakeService.LastUserName);
        CollectionAssert.AreEquivalent(
            new[] { "eshop-pro", "basic-plan" },
            model.Subscriptions.Select(subscription => subscription.PlanHandle).ToArray());
    }

    [TestMethod]
    public async Task MySubscriptionsRequiresAuthentication()
    {
        var client = Factory.CreateClient();

        var response = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static HttpClient CreateAuthenticatedClient()
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent JsonContent(object value)
    {
        return new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(body, JsonOptions)!;
    }

    private static SubscriptionInfo BuildSubscription(string planHandle, int priceInCents)
    {
        return new SubscriptionInfo
        {
            Id = 123,
            Reference = $"eshop-user:demouser@microsoft.com:plan:{planHandle}",
            PlanHandle = planHandle,
            PlanName = planHandle == "eshop-pro" ? "Pro Plan" : "Basic Plan",
            ProductId = 10,
            PriceInCents = priceInCents,
            Currency = "USD",
            State = "active",
            NextBillingDate = new DateTimeOffset(2027, 1, 18, 0, 0, 0, TimeSpan.Zero),
            CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 18, 0, 0, 0, TimeSpan.Zero),
            NextAssessmentAt = new DateTimeOffset(2027, 1, 18, 0, 0, 0, TimeSpan.Zero),
            Interval = 1,
            IntervalUnit = "month",
            CustomerId = 42,
            CreatedAt = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero),
            Product = new SubscriptionPlan
            {
                Id = 10,
                Handle = planHandle,
                Name = planHandle == "eshop-pro" ? "Pro Plan" : "Basic Plan",
                PriceInCents = priceInCents,
                Interval = 1,
                IntervalUnit = "month"
            }
        };
    }

    private static SubscriptionPlanDto AssertPlan(SubscriptionPlanDto plan)
    {
        Assert.IsNotNull(plan);
        return plan;
    }

    private sealed class FakeSubscriptionService : ISubscriptionService
    {
        public IReadOnlyList<SubscriptionPlan> Plans { get; set; } = Array.Empty<SubscriptionPlan>();
        public SubscribeResult SubscribeResult { get; set; } = new();
        public Exception? SubscribeException { get; set; }
        public IReadOnlyList<SubscriptionInfo> Subscriptions { get; set; } = Array.Empty<SubscriptionInfo>();
        public string? LastUserName { get; private set; }
        public string? LastPlanHandle { get; private set; }

        public void Reset()
        {
            Plans = Array.Empty<SubscriptionPlan>();
            SubscribeResult = new SubscribeResult();
            SubscribeException = null;
            Subscriptions = Array.Empty<SubscriptionInfo>();
            LastUserName = null;
            LastPlanHandle = null;
        }

        public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Plans);
        }

        public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
        {
            LastUserName = userName;
            LastPlanHandle = planHandle;
            if (SubscribeException is not null)
            {
                throw SubscribeException;
            }

            return Task.FromResult(SubscribeResult);
        }

        public Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
        {
            LastUserName = userName;
            return Task.FromResult(Subscriptions);
        }
    }
}
