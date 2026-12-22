using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private static WebApplicationFactory<Program> CreateFactory(FakeSubscriptionService service) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(ISubscriptionService));
                if (descriptor is not null)
                {
                    services.Remove(descriptor);
                }

                services.AddScoped<ISubscriptionService>(_ => service);
            });
        });

    private static HttpClient CreateClient(FakeSubscriptionService service, out string userId)
    {
        var (token, id) = ApiTokenHelper.CreateUserToken();
        userId = id;
        var client = CreateFactory(service).CreateClient();

        // See ProgramTest.NewClient: target https directly so the http->https redirect cannot
        // strip the Authorization header before it reaches JWT authentication.
        client.BaseAddress = new Uri("https://localhost");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task SubscriptionPlans_RequireAuthentication()
    {
        using var factory = CreateFactory(new FakeSubscriptionService());
        var response = await factory.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnPlansFromService()
    {
        var service = new FakeSubscriptionService();
        service.Plans.Add(new SubscriptionPlanDto(
            Id: 7126957, Handle: "eshop-pro", Name: "Pro Plan", Description: null,
            PriceInCents: 29900, Interval: 1, IntervalUnit: "month",
            InitialChargeInCents: null, TrialPriceInCents: null, TrialInterval: null,
            TrialIntervalUnit: null, RequireCreditCard: false));

        using var factory = CreateFactory(service);
        var (token, _) = ApiTokenHelper.CreateUserToken();
        var client = factory.CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(1, model!.SubscriptionPlans.Count);
        Assert.AreEqual("eshop-pro", model.SubscriptionPlans[0].Handle);
        Assert.AreEqual(29900, model.SubscriptionPlans[0].PriceInCents);
    }

    [TestMethod]
    public async Task Subscribe_CreatesSubscriptionAndPassesCallerIdentity()
    {
        var service = new FakeSubscriptionService();
        service.NextSubscribeResult = new SubscribeResultDto(
            Subscription: new MySubscriptionDto(
                Id: 123, State: "active", ProductHandle: "eshop-pro", ProductName: "Pro Plan",
                ProductPriceInCents: 29900, Interval: 1, IntervalUnit: "month",
                CurrentPeriodStartedAt: null, CurrentPeriodEndsAt: null,
                NextAssessmentAt: new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero),
                CreatedAt: null, ActivatedAt: null, CanceledAt: null,
                PaymentCollectionMethod: "remittance"),
            AlreadySubscribed: false,
            MaxioCustomerId: 456);

        var client = CreateClient(service, out var userId);
        var response = await client.PostAsync("api/subscriptions",
            new StringContent("{\"productHandle\":\"eshop-pro\"}", System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);

        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsFalse(model!.AlreadySubscribed);
        Assert.AreEqual(123, model.Subscription.Id);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.ProductHandle);
        Assert.IsNotNull(model.Subscription.NextAssessmentAt);
        Assert.AreEqual(456, model.MaxioCustomerId);

        // The endpoint must pass the caller's identity from the JWT to the service.
        Assert.IsNotNull(service.LastCommand);
        Assert.AreEqual(userId, service.LastCommand!.UserId);
        Assert.AreEqual("eshop-pro", service.LastCommand.ProductHandle);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsOkWhenAlreadySubscribed()
    {
        var service = new FakeSubscriptionService();
        service.NextSubscribeResult = new SubscribeResultDto(
            Subscription: new MySubscriptionDto(
                Id: 123, State: "active", ProductHandle: "eshop-pro", ProductName: "Pro Plan",
                ProductPriceInCents: 29900, Interval: 1, IntervalUnit: "month",
                CurrentPeriodStartedAt: null, CurrentPeriodEndsAt: null,
                NextAssessmentAt: null, CreatedAt: null, ActivatedAt: null, CanceledAt: null,
                PaymentCollectionMethod: "remittance"),
            AlreadySubscribed: true,
            MaxioCustomerId: 456);

        var client = CreateClient(service, out _);
        var response = await client.PostAsync("api/subscriptions",
            new StringContent("{\"productHandle\":\"eshop-pro\"}", System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsTrue(model!.AlreadySubscribed);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnCallerSubscriptions()
    {
        var service = new FakeSubscriptionService();
        service.Subscriptions.Add(new MySubscriptionDto(
            Id: 123, State: "active", ProductHandle: "eshop-pro", ProductName: "Pro Plan",
            ProductPriceInCents: 29900, Interval: 1, IntervalUnit: "month",
            CurrentPeriodStartedAt: null, CurrentPeriodEndsAt: null,
            NextAssessmentAt: new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero),
            CreatedAt: null, ActivatedAt: null, CanceledAt: null,
            PaymentCollectionMethod: "remittance"));

        var client = CreateClient(service, out var userId);
        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(1, model!.Subscriptions.Count);
        Assert.AreEqual(123, model.Subscriptions[0].Id);
        Assert.AreEqual(userId, service.LastListedUserId);
    }

    [TestMethod]
    public async Task MySubscriptions_RequireAuthentication()
    {
        using var factory = CreateFactory(new FakeSubscriptionService());
        var response = await factory.CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>In-memory stand-in for the Maxio-backed subscription service.</summary>
public class FakeSubscriptionService : ISubscriptionService
{
    public List<SubscriptionPlanDto> Plans { get; } = new();

    public List<MySubscriptionDto> Subscriptions { get; } = new();

    public SubscribeResultDto? NextSubscribeResult { get; set; }

    public SubscribeCommand? LastCommand { get; private set; }

    public string? LastListedUserId { get; private set; }

    public Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlanDto>>(Plans);

    public Task<SubscribeResultDto> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken)
    {
        LastCommand = command;
        return Task.FromResult(NextSubscribeResult ?? throw new InvalidOperationException("No result configured."));
    }

    public Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        LastListedUserId = userId;
        return Task.FromResult<IReadOnlyList<MySubscriptionDto>>(Subscriptions);
    }
}