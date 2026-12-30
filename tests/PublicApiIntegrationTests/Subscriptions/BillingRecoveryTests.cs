using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class BillingRecoveryTests
{
    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutRepeatingWrites()
    {
        var handler = new LostResponseHandler();
        var service = CreateService(handler);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };

        var result = await service.Subscribe(user, "plan-a", CancellationToken.None);
        var repeated = await service.Subscribe(user, "plan-a", CancellationToken.None);

        Assert.AreEqual(45, result.Id);
        Assert.AreEqual(result.Id, repeated.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedCustomerClaimBlocksResendUntilProviderRecordAppears()
    {
        var handler = new LostResponseHandler { HideCustomer = true };
        var service = CreateService(handler);
        var user = new ApplicationUser { Id = "user-2", Email = "shopper@example.test" };

        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerWrites);
        handler.HideCustomer = false;
        var result = await service.Subscribe(user, "plan-a", CancellationToken.None);
        Assert.AreEqual(45, result.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedSubscriptionClaimBlocksResendUntilProviderRecordAppears()
    {
        var handler = new LostResponseHandler { HideSubscription = true };
        var service = CreateService(handler);
        var user = new ApplicationUser { Id = "user-3", Email = "shopper@example.test" };

        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        Assert.AreEqual(1, handler.SubscriptionWrites);
        handler.HideSubscription = false;
        var result = await service.Subscribe(user, "plan-a", CancellationToken.None);
        Assert.AreEqual(45, result.Id);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task EmptySuccessfulLookupDoesNotTriggerSubscriptionWrite()
    {
        var handler = new LostResponseHandler { EmptySubscriptionLookup = true };
        var service = CreateService(handler);
        var user = new ApplicationUser { Id = "user-4", Email = "shopper@example.test" };

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    private static SubscriptionBillingService CreateService(LostResponseHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        return new SubscriptionBillingService(client, new MaxioSettings { ProductFamilyHandle = "family" },
            new CatalogContext(dbOptions), NullLogger<SubscriptionBillingService>.Instance);
    }

    private sealed class LostResponseHandler : HttpMessageHandler
    {
        private bool _customerCreated;
        private bool _subscriptionCreated;
        public bool HideCustomer { get; set; }
        public bool HideSubscription { get; set; }
        public bool EmptySubscriptionLookup { get; set; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Reply(HttpStatusCode.OK,
                "[{\"product\":{\"id\":12,\"name\":\"Plan A\",\"handle\":\"plan-a\",\"price_in_cents\":2900}}]");
            if (path.EndsWith("/customers/lookup.json")) return _customerCreated && !HideCustomer
                ? Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":23}}") : Reply(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                CustomerWrites++; _customerCreated = true;
                throw new HttpRequestException("Simulated lost customer response");
            }
            if (path.EndsWith("/subscriptions/lookup.json") && EmptySubscriptionLookup)
                return Reply(HttpStatusCode.OK, "{\"subscription\":null}");
            if (path.EndsWith("/subscriptions/lookup.json")) return _subscriptionCreated && !HideSubscription
                ? Reply(HttpStatusCode.OK, "{\"subscription\":{\"id\":45,\"customer\":{\"id\":23},\"product\":{\"handle\":\"plan-a\"}}}")
                : Reply(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++; _subscriptionCreated = true;
                throw new HttpRequestException("Simulated lost subscription response");
            }
            throw new InvalidOperationException("Unexpected test request: " + path);
        }

        private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string json) => Task.FromResult(
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
