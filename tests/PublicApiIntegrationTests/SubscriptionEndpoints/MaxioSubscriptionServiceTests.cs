using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    [TestMethod]
    public async Task Subscribe_CreatesThenReturnsExisting_OnRepeatedCall()
    {
        var stub = new MaxioStub();
        using var provider = BuildProvider(stub);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

        var first = await service.SubscribeAsync("user-1", "demouser@microsoft.com", "basic-plan", CancellationToken.None);
        var second = await service.SubscribeAsync("user-1", "demouser@microsoft.com", "basic-plan", CancellationToken.None);

        Assert.IsFalse(first.AlreadyExisted);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual("basic-plan", first.Subscription.PlanHandle);
        Assert.AreEqual(2900, first.Subscription.PriceInCents);
        Assert.IsNotNull(first.Subscription.NextBillingDateUtc);

        Assert.IsTrue(second.AlreadyExisted);
        Assert.AreEqual(first.Subscription.SubscriptionId, second.Subscription.SubscriptionId);
        Assert.AreEqual(1, stub.CustomerPosts);
        Assert.AreEqual(1, stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task Subscribe_DefaultsToProPlan_WhenPlanOmitted()
    {
        var stub = new MaxioStub();
        using var provider = BuildProvider(stub);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

        var result = await service.SubscribeAsync("user-2", "demouser@microsoft.com", null, CancellationToken.None);

        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual(29900, result.Subscription.PriceInCents);
    }

    [TestMethod]
    public async Task Subscribe_RejectsUnknownPlan_BeforeAnyWrite()
    {
        var stub = new MaxioStub();
        using var provider = BuildProvider(stub);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => service.SubscribeAsync("user-3", "demouser@microsoft.com", "does-not-exist", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.PlanNotFound, ex.Kind);
        Assert.AreEqual(0, stub.CustomerPosts);
        Assert.AreEqual(0, stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task Subscribe_ConcurrentDoubleSubmit_CreatesOnlyOneSubscription()
    {
        var stub = new MaxioStub { SubscriptionCreateDelay = TimeSpan.FromMilliseconds(400) };
        using var provider = BuildProvider(stub);

        async Task<(SubscriptionResultView? Result, BillingException? Error)> Attempt()
        {
            using var scope = provider.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();
            try
            {
                var result = await service.SubscribeAsync(
                    "user-4",
                    "demouser@microsoft.com",
                    "eshop-pro",
                    CancellationToken.None);
                return (new SubscriptionResultView(result.AlreadyExisted), null);
            }
            catch (BillingException ex)
            {
                return (null, ex);
            }
        }

        var attempts = await Task.WhenAll(Attempt(), Attempt());

        Assert.AreEqual(1, stub.SubscriptionPosts);
        Assert.AreEqual(1, stub.CustomerPosts);
        Assert.AreEqual(2, attempts.Length);

        var created = attempts.Count(a => a.Result is { AlreadyExisted: false });
        var other = attempts.Single(a => a.Result is null or { AlreadyExisted: true });
        Assert.AreEqual(1, created);
        Assert.IsTrue(other.Error is null || other.Error.Kind == BillingFailureKind.InProgress);
    }

    [TestMethod]
    public async Task Subscribe_ReconcilesUnknownSubscriptionCreateOutcome()
    {
        var stub = new MaxioStub { FailSubscriptionCreate = true };
        using var provider = BuildProvider(stub);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

        var result = await service.SubscribeAsync("user-5", "demouser@microsoft.com", "basic-plan", CancellationToken.None);

        Assert.IsFalse(result.AlreadyExisted);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.AreEqual(1, stub.SubscriptionPosts);
        Assert.IsTrue(stub.SubscriptionLookups >= 2, "The pre-write lookup and the reconciliation lookup should both run.");
    }

    [TestMethod]
    public async Task Subscribe_ReconcilesUnknownCustomerCreateOutcome()
    {
        var stub = new MaxioStub { FailCustomerCreate = true };
        using var provider = BuildProvider(stub);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

        var result = await service.SubscribeAsync("user-6", "demouser@microsoft.com", "basic-plan", CancellationToken.None);

        Assert.IsFalse(result.AlreadyExisted);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.AreEqual(1, stub.CustomerPosts);
        Assert.AreEqual(1, stub.SubscriptionPosts);
        Assert.IsTrue(stub.CustomerLookups >= 2, "The pre-write lookup and the reconciliation lookup should both run.");
    }

    [TestMethod]
    public async Task GetSubscriptions_ReturnsEmpty_WhenNoLocalMappingExists()
    {
        var stub = new MaxioStub();
        using var provider = BuildProvider(stub);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

        var result = await service.GetSubscriptionsAsync("user-without-mapping", CancellationToken.None);

        Assert.AreEqual(0, result.Count);
        Assert.AreEqual(0, stub.CustomerLookups);
    }

    private static ServiceProvider BuildProvider(MaxioStub stub)
    {
        var services = new ServiceCollection();
        var databaseName = "subscriptions-" + Guid.NewGuid();
        services.AddLogging();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddSingleton<IOptions<MaxioOptions>>(Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        }));
        services.AddSingleton<MaxioAdvancedBillingClient>(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                }
            };
            return new MaxioAdvancedBillingClient(
                new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan },
                options);
        });
        services.AddScoped<MaxioSubscriptionService>();
        return services.BuildServiceProvider();
    }

    private sealed record SubscriptionResultView(bool AlreadyExisted);

    private sealed class MaxioStub : HttpMessageHandler
    {
        private int _customerPosts;
        private int _subscriptionPosts;
        private int _customerLookups;
        private int _subscriptionLookups;
        private string _lastSubscriptionHandle = "basic-plan";

        public bool FailCustomerCreate { get; set; }
        public bool FailSubscriptionCreate { get; set; }
        public TimeSpan SubscriptionCreateDelay { get; set; }

        public int CustomerPosts => _customerPosts;
        public int SubscriptionPosts => _subscriptionPosts;
        public int CustomerLookups => _customerLookups;
        public int SubscriptionLookups => _subscriptionLookups;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method;

            if (method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, """{"site":{"id":1,"subdomain":"test-site","relationship_invoicing_enabled":false}}""");
            }

            if (method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                Interlocked.Increment(ref _customerLookups);
                return CustomerExists
                    ? Json(HttpStatusCode.OK, CustomerJson)
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (method == HttpMethod.Post && path == "/customers.json")
            {
                Interlocked.Increment(ref _customerPosts);
                CustomerExists = true;
                if (FailCustomerCreate)
                {
                    throw new HttpRequestException("Simulated connection drop after the customer was created.");
                }

                return Json(HttpStatusCode.Created, CustomerJson);
            }

            if (method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                Interlocked.Increment(ref _subscriptionLookups);
                return SubscriptionExists
                    ? Json(HttpStatusCode.OK, SubscriptionJson(_lastSubscriptionHandle))
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var body = request.Content is null
                    ? null
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var document = JsonDocument.Parse(body);
                    _lastSubscriptionHandle = document.RootElement
                        .GetProperty("subscription")
                        .GetProperty("product_handle")
                        .GetString() ?? "basic-plan";
                }

                Interlocked.Increment(ref _subscriptionPosts);
                if (SubscriptionCreateDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SubscriptionCreateDelay, cancellationToken);
                }

                SubscriptionExists = true;
                if (FailSubscriptionCreate)
                {
                    throw new HttpRequestException("Simulated connection drop after the subscription was created.");
                }

                return Json(HttpStatusCode.Created, SubscriptionJson(_lastSubscriptionHandle));
            }

            if (method == HttpMethod.Get &&
                path.StartsWith("/customers/", StringComparison.Ordinal) &&
                path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "[" + SubscriptionJson(_lastSubscriptionHandle) + "]");
            }

            return Json(HttpStatusCode.NotFound, "{}");
        }

        public bool CustomerExists { get; private set; }
        public bool SubscriptionExists { get; private set; }

        private const string ProductsJson = """
        [
          {"product":{"id":1,"name":"Pro Plan","handle":"eshop-pro","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"request_credit_card":true}},
          {"product":{"id":2,"name":"Basic Plan","handle":"basic-plan","description":null,"price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false,"request_credit_card":true}}
        ]
        """;

        private const string CustomerJson =
            """{"customer":{"id":1001,"reference":"eshop-customer","email":"demouser@microsoft.com","first_name":"Demouser","last_name":"Customer"}}""";

        private static string SubscriptionJson(string handle) =>
            handle == "eshop-pro"
                ? """{"subscription":{"id":2001,"reference":"eshop-subscription","state":"active","product_price_in_cents":29900,"currency":"USD","current_period_ends_at":"2027-01-24T00:00:00Z","next_assessment_at":"2027-01-24T00:00:00Z","activated_at":"2026-12-24T00:00:00Z","product":{"id":1,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900}}}"""
                : """{"subscription":{"id":2002,"reference":"eshop-subscription","state":"active","product_price_in_cents":2900,"currency":"USD","current_period_ends_at":"2027-01-24T00:00:00Z","next_assessment_at":"2027-01-24T00:00:00Z","activated_at":"2026-12-24T00:00:00Z","product":{"id":2,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900}}}""";

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}