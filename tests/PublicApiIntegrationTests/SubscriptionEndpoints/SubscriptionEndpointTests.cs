using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Verifies the subscription endpoints' wiring: JWT authentication, user resolution from the
/// token, request validation, response serialization, and Maxio error mapping. The billing
/// service is stubbed, so no Maxio credentials or network access are required.
/// </summary>
[TestClass]
public class SubscriptionEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>In-memory stand-in for the Maxio-backed subscription service.</summary>
    private sealed class FakeMaxioSubscriptionService : IMaxioSubscriptionService
    {
        public List<SubscriptionPlan> Plans { get; } = new()
        {
            new SubscriptionPlan("eshop-pro", "Pro Plan", "The Pro plan.", 29900, 1, "month", false)
        };

        public List<UserSubscription> Subscriptions { get; } = new();

        public SubscriptionSignupInfo? LastSignupInfo { get; private set; }
        public string? LastPlanHandle { get; private set; }
        public Exception? SubscribeError { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);
        }

        public Task<UserSubscription> SubscribeAsync(SubscriptionSignupInfo signupInfo, string planHandle, CancellationToken cancellationToken = default)
        {
            LastSignupInfo = signupInfo;
            LastPlanHandle = planHandle;

            if (SubscribeError is not null)
            {
                throw SubscribeError;
            }

            var subscription = new UserSubscription(
                Id: 123,
                State: "active",
                PlanHandle: planHandle,
                PlanName: "Pro Plan",
                PriceInCents: 29900,
                Interval: 1,
                IntervalUnit: "month",
                NextBillingDate: new DateTime(2027, 1, 22, 0, 0, 0, DateTimeKind.Utc),
                CreatedAt: new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
                ActivatedAt: new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
                ExpiresAt: null);

            Subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }

        public Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(SubscriptionSignupInfo signupInfo, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<UserSubscription>>(Subscriptions);
        }
    }

    private sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
    {
        public FakeMaxioSubscriptionService FakeService { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureTestServices(services =>
            {
                // Replace the Maxio-backed service with the in-memory fake.
                services.AddSingleton<IMaxioSubscriptionService>(FakeService);
            });
        }

        /// <summary>
        /// A client pointed at the test server's https endpoint. See ProgramTest.NewClient for
        /// why: requests to the http address are 307-redirected across schemes, and HttpClient
        /// strips the Authorization header on such redirects.
        /// </summary>
        public HttpClient NewClient()
        {
            var client = CreateClient();
            var httpsAddress = ProgramTest.GetHttpsAddress(this);
            if (httpsAddress is not null)
            {
                client.BaseAddress = httpsAddress;
            }

            return client;
        }
    }

    private static HttpRequestMessage AuthenticatedRequest(HttpMethod method, string uri, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return request;
    }

    [TestMethod]
    public async Task SubscriptionPlansRequiresAuthentication()
    {
        using var factory = new SubscriptionApiFactory();
        var response = await factory.NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlansReturnsPlans()
    {
        using var factory = new SubscriptionApiFactory();
        var response = await factory.NewClient().SendAsync(
            AuthenticatedRequest(HttpMethod.Get, "api/subscription-plans"));
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var model = JsonSerializer.Deserialize<ListSubscriptionPlansResponse>(body, JsonOptions);

        Assert.IsNotNull(model);
        var plan = AssertHasSinglePlan(model!);
        Assert.AreEqual("eshop-pro", plan.Handle);
        Assert.AreEqual("Pro Plan", plan.Name);
        Assert.AreEqual(29900, plan.PriceInCents);
        Assert.AreEqual("month", plan.IntervalUnit);
    }

    [TestMethod]
    public async Task CreateSubscriptionResolvesUserFromTokenAndReturnsSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        var content = new StringContent("{\"productHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");
        var response = await factory.NewClient().SendAsync(
            AuthenticatedRequest(HttpMethod.Post, "api/subscriptions", content));
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var model = JsonSerializer.Deserialize<CreateSubscriptionResponse>(body, JsonOptions);

        Assert.IsNotNull(model);
        Assert.AreEqual(123, model!.Subscription.Id);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.IsNotNull(model.Subscription.NextBillingDate);

        // The endpoint must resolve the JWT's user and pass the identity to the billing service.
        Assert.AreEqual("demouser@microsoft.com", factory.FakeService.LastSignupInfo!.UserName);
        Assert.AreEqual("eshop-pro", factory.FakeService.LastPlanHandle);
    }

    [TestMethod]
    public async Task CreateSubscriptionRequiresAuthentication()
    {
        using var factory = new SubscriptionApiFactory();
        var content = new StringContent("{\"productHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");
        var response = await factory.NewClient().PostAsync("api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscriptionRejectsMissingPlanHandle()
    {
        using var factory = new SubscriptionApiFactory();
        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await factory.NewClient().SendAsync(
            AuthenticatedRequest(HttpMethod.Post, "api/subscriptions", content));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscriptionMapsBillingAuthFailureToBadGateway()
    {
        using var factory = new SubscriptionApiFactory();
        factory.FakeService.SubscribeError = new MaxioApiException(401, "The Maxio API call POST subscriptions.json failed with status code 401.");
        var content = new StringContent("{\"productHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");

        var response = await factory.NewClient().SendAsync(
            AuthenticatedRequest(HttpMethod.Post, "api/subscriptions", content));

        // The caller's JWT is fine — an upstream credential failure must not surface as 401.
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptionsRequiresAuthentication()
    {
        using var factory = new SubscriptionApiFactory();
        var response = await factory.NewClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsEmptyListForUserWithoutCustomer()
    {
        using var factory = new SubscriptionApiFactory();
        var response = await factory.NewClient().SendAsync(
            AuthenticatedRequest(HttpMethod.Get, "api/my-subscriptions"));
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var model = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(body, JsonOptions);

        Assert.IsNotNull(model);
        Assert.AreEqual(0, model!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsEnrollmentsAfterSubscribing()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.NewClient();

        var content = new StringContent("{\"productHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");
        var createResponse = await client.SendAsync(AuthenticatedRequest(HttpMethod.Post, "api/subscriptions", content));
        createResponse.EnsureSuccessStatusCode();

        var listResponse = await client.SendAsync(AuthenticatedRequest(HttpMethod.Get, "api/my-subscriptions"));
        listResponse.EnsureSuccessStatusCode();

        var body = await listResponse.Content.ReadAsStringAsync();
        var model = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(body, JsonOptions);

        Assert.IsNotNull(model);
        var subscription = AssertHasSingleSubscription(model!);
        Assert.AreEqual(123, subscription.Id);
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
    }

    private static SubscriptionPlanDto AssertHasSinglePlan(ListSubscriptionPlansResponse response)
    {
        Assert.AreEqual(1, response.SubscriptionPlans.Count);
        return response.SubscriptionPlans[0];
    }

    private static SubscriptionDto AssertHasSingleSubscription(ListMySubscriptionsResponse response)
    {
        Assert.AreEqual(1, response.Subscriptions.Count);
        return response.Subscriptions[0];
    }
}