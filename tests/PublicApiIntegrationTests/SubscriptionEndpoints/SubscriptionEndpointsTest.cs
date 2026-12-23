using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Covers the HTTP surface with the billing service stubbed out; nothing here talks to Maxio.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly StubSubscriptionService _service = new();
    private static WebApplicationFactory<Program> _application = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ISubscriptionService>(_service)));
    }

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void TestInitialize() => _service.Reset();

    private static HttpClient CreateClient(string? token)
    {
        var client = _application.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string uri)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await CreateClient(token: null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken())
            .GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual("pro", response!.SubscriptionPlans[0].Handle);
        Assert.AreEqual(299m, response.SubscriptionPlans[0].Price);
    }

    [TestMethod]
    public async Task SubscribesTheUserOfTheTokenAndReportsWhetherAnythingWasCreated()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("demouser@microsoft.com", _service.LastSubscriber!.UserName);

        var subscription = (await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription!;
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(subscription.Id, mine!.Subscriptions[0].Id);
    }

    [DataTestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":\" \"}")]
    [DataRow("{not json")]
    [DataRow("")]
    public async Task RejectsAMalformedRequest(string body)
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public static IEnumerable<object[]> Failures => new[]
    {
        new object[] { new SubscriptionPlanNotFoundException("pro"), HttpStatusCode.NotFound },
        new object[] { new BillingRejectedException(new[] { "No payment method" }), HttpStatusCode.UnprocessableEntity },
        new object[] { new BillingProviderException("Try later", isTransient: true), HttpStatusCode.ServiceUnavailable },
        new object[] { new BillingProviderException("Broken", isTransient: false), HttpStatusCode.BadGateway }
    };

    [DataTestMethod]
    [DynamicData(nameof(Failures))]
    public async Task TranslatesBillingFailures(Exception failure, HttpStatusCode expected)
    {
        _service.Failure = failure;

        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(failure.Message, (await response.Content.ReadFromJsonAsync<ErrorDetails>())!.Message);
    }

    [TestMethod]
    public async Task RespondsServiceUnavailableWhenMaxioIsNotConfigured()
    {
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.PostConfigure<MaxioOptions>(options => options.ApiKey = null)));
        var client = application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private class StubSubscriptionService : ISubscriptionService
    {
        private ShopperSubscription? _subscription;

        public Exception? Failure { get; set; }
        public Subscriber? LastSubscriber { get; private set; }

        public void Reset() => (_subscription, Failure, LastSubscriber) = (null, null, null);

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { new SubscriptionPlan { Handle = "pro", Name = "Pro", Price = 299m } });

        public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            LastSubscriber = subscriber;
            var created = _subscription is null;
            _subscription ??= new ShopperSubscription
            {
                Id = 42, PlanHandle = planHandle, State = "active", Price = 299m, NextBillingDate = DateTimeOffset.UtcNow.AddMonths(1)
            };
            return Task.FromResult(new SubscribeResult(_subscription, created));
        }

        public Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShopperSubscription>>(_subscription is null ? Array.Empty<ShopperSubscription>() : new[] { _subscription });
    }
}
