using System;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class BillingRecoveryTests
{
    [TestMethod]
    public async Task AuthenticatedUserCanReadEmptySubscriptions()
    {
        using var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, response.Headers.WwwAuthenticate.ToString());
    }

    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ConnectionLostAfterProviderWriteIsReconciledWithoutASecondWrite(bool failCustomer, bool failSubscription)
    {
        var handler = new BillingHandler { FailCustomer = failCustomer, FailSubscription = failSubscription };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MaxioAdvancedBillingClient(http, new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new AppIdentityDbContext(options);
        var service = new BillingService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<BillingService>.Instance);
        var user = new ApplicationUser { Id = "user-1", UserName = "user@example.invalid", Email = "user@example.invalid" };

        var first = await service.Subscribe(user, "plan", CancellationToken.None);
        var second = await service.Subscribe(user, "plan", CancellationToken.None);

        Assert.AreEqual(42, first.Id);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedSubscriptionWriteIsNotSentAgain()
    {
        var handler = new BillingHandler { FailSubscription = true, LoseSubscription = true };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MaxioAdvancedBillingClient(http, new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new AppIdentityDbContext(options);
        var service = new BillingService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<BillingService>.Instance);
        var user = new ApplicationUser { Id = "user-1", UserName = "user@example.invalid", Email = "user@example.invalid" };

        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(), "after first write");
        await service.Recover(CancellationToken.None);
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(), "after repeat");
        Assert.AreEqual(1, handler.SubscriptionWrites, "after repeat");
        handler.MakeSubscriptionVisible();
        await service.Recover(CancellationToken.None);
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(), "after recovery");
        var recovered = await service.Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(42, recovered.Id);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentClaimsPreventDuplicateCustomerAndSubscription()
    {
        var handler = new BillingHandler { BlockCustomer = true };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MaxioAdvancedBillingClient(http, new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(), Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new AppIdentityDbContext(options);
        using var db2 = new AppIdentityDbContext(options);
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        var first = new BillingService(client, settings, db1, NullLogger<BillingService>.Instance);
        var second = new BillingService(client, settings, db2, NullLogger<BillingService>.Instance);
        var user = new ApplicationUser { Id = "user-1", UserName = "user@example.invalid", Email = "user@example.invalid" };
        var inFlight = first.Subscribe(user, "plan", CancellationToken.None);
        await handler.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => second.Subscribe(user, "plan", CancellationToken.None));
        }
        finally { handler.ResumeCustomer.TrySetResult(); }
        Assert.AreEqual(42, (await inFlight).Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool FailCustomer { get; set; }
        public bool FailSubscription { get; set; }
        public bool LoseSubscription { get; set; }
        public bool BlockCustomer { get; set; }
        public TaskCompletionSource CustomerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        private string? _customerReference;
        private string? _subscriptionReference;
        private string? _pendingSubscriptionReference;
        public void MakeSubscriptionVisible() => _subscriptionReference = _pendingSubscriptionReference;
        private const string Customer = "{\"customer\":{\"id\":7}}";
        private const string Subscription = "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":2900,\"product\":{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\"}}}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families", StringComparison.Ordinal))
                return Json("[{\"product\":{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
                return _customerReference == null ? new(HttpStatusCode.NotFound) : Json(Customer);
            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
                return _subscriptionReference == null ? new(HttpStatusCode.NotFound) : Json(Subscription);
            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (BlockCustomer)
                {
                    CustomerStarted.TrySetResult();
                    await ResumeCustomer.Task.WaitAsync(cancellationToken);
                }
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                if (FailCustomer) { FailCustomer = false; throw new HttpRequestException("Connection lost after write"); }
                return Json(Customer);
            }
            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _pendingSubscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                if (!LoseSubscription) _subscriptionReference = _pendingSubscriptionReference;
                if (FailSubscription) { FailSubscription = false; throw new HttpRequestException("Connection lost after write"); }
                return Json(Subscription);
            }
            throw new InvalidOperationException("Unexpected SDK request.");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
