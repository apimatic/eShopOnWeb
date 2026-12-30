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

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutRepeatingWrites()
    {
        var handler = new BillingHandler { PersistCustomer = true, PersistSubscription = true };
        await using var db = Context();
        var service = Service(handler, db);
        var user = User();
        var result = await service.Subscribe(user, "plan", CancellationToken.None);
        var repeated = await service.Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(result.Id, repeated.Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnresolvedWriteKeepsItsClaimAndIsNotRepeated()
    {
        var handler = new BillingHandler { PersistCustomer = true, PersistSubscription = false };
        await using var db = Context();
        var service = Service(handler, db);
        var user = User();
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnresolvedCustomerWriteIsNotRepeated()
    {
        var handler = new BillingHandler { PersistCustomer = false };
        await using var db = Context();
        var service = Service(handler, db);
        var user = User();
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(0, handler.SubscriptionPosts);
    }

    private static ApplicationUser User() => new() { Id = "test-user", Email = "test@example.invalid" };
    private static CatalogContext Context() => new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private static SubscriptionService Service(BillingHandler handler, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        return new SubscriptionService(new MaxioAdvancedBillingClient(new HttpClient(handler), options), new MaxioSettings { Subdomain = "test", ProductFamilyHandle = "family" }, db);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool PersistCustomer { get; init; }
        public bool PersistSubscription { get; init; }
        public int CustomerPosts { get; private set; }
        public int SubscriptionPosts { get; private set; }
        private bool _customerExists;
        private bool _subscriptionExists;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Reply(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\"}}");
            if (path == "/products.json") return Reply(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"plan\",\"product_family\":{\"handle\":\"family\"},\"price_in_cents\":2900}}]");
            if (path == "/customers/lookup.json") return Reply(_customerExists ? HttpStatusCode.OK : HttpStatusCode.NotFound, _customerExists ? "{\"customer\":{\"id\":12}}" : "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerPosts++;
                _customerExists = PersistCustomer;
                throw new HttpRequestException("Connection lost after send");
            }
            if (path == "/subscriptions/lookup.json") return Reply(_subscriptionExists ? HttpStatusCode.OK : HttpStatusCode.NotFound, _subscriptionExists ? "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product\":{\"handle\":\"plan\",\"price_in_cents\":2900}}}" : "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionPosts++;
                _subscriptionExists = PersistSubscription;
                throw new HttpRequestException("Connection lost after send");
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }
        private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string json) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
