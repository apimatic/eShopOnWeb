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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task LostCreateResponseIsReconciledWithoutAnotherWrite(string failure)
    {
        var handler = new BillingHandler(failure);
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(options);
        var service = CreateService(handler, db);
        var user = new ApplicationUser { Id = "test-user", Email = "user@example.test" };

        var result = await service.Subscribe(user, "plan");
        Assert.AreEqual("complete", result.Status);
        Assert.AreEqual(12, result.Subscription!.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual("complete", (await service.Mine(user.Id)).Status);

        await using var secondDb = new AppIdentityDbContext(options);
        var repeated = await CreateService(handler, secondDb).Subscribe(user, "plan");
        Assert.AreEqual("complete", repeated.Status);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedWriteRemainsClaimedAndIsNotRetried()
    {
        var handler = new BillingHandler("unresolved-subscription");
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "test-user", Email = "user@example.test" };
        Assert.AreEqual("pending", (await CreateService(handler, db).Subscribe(user, "plan")).Status);
        await using var secondDb = new AppIdentityDbContext(options);
        Assert.AreEqual("pending", (await CreateService(handler, secondDb).Subscribe(user, "plan")).Status);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        handler.CompleteSubscription();
        var claim = await secondDb.SubscriptionClaims.SingleAsync();
        claim.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-2);
        await secondDb.SaveChangesAsync();
        await CreateService(handler, secondDb).ReconcilePending();
        Assert.AreEqual("complete", (await CreateService(handler, secondDb).Mine(user.Id)).Status);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task BackgroundRecoveryContinuesAfterCustomerBecomesVisible()
    {
        var handler = new BillingHandler("delayed-customer");
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(options);
        var service = CreateService(handler, db);
        var user = new ApplicationUser { Id = "test-user", Email = "user@example.test" };
        Assert.AreEqual("pending", (await service.Subscribe(user, "plan")).Status);
        var claim = await db.SubscriptionClaims.SingleAsync();
        claim.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        await service.ReconcilePending();
        Assert.AreEqual("complete", (await service.Mine(user.Id)).Status);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private static SubscriptionService CreateService(BillingHandler handler, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionService>.Instance);
    }

    private sealed class BillingHandler(string failure) : HttpMessageHandler
    {
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        private bool _customer;
        private bool _subscription;
        private bool _failedLookup;
        public void CompleteSubscription() => _subscription = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.EndsWith("/products.json")) return Json(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900}}]");
            if (path == "/customers/lookup.json")
            {
                if (_customer && failure == "delayed-customer" && !_failedLookup)
                {
                    _failedLookup = true;
                    return Json(HttpStatusCode.ServiceUnavailable, "{}");
                }
                return _customer ? Customer() : Json(HttpStatusCode.NotFound, "{}");
            }
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                _customer = true;
                if (failure == "customer" || failure == "delayed-customer") throw new HttpRequestException("connection lost after create");
                return Customer();
            }
            if (path == "/subscriptions/lookup.json") return _subscription ? Subscription() : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                _subscription = failure != "unresolved-subscription";
                if (failure == "subscription" || failure == "unresolved-subscription") throw new HttpRequestException("connection lost after create");
                return Subscription();
            }
            throw new InvalidOperationException("Unexpected request " + path);
        }

        private static Task<HttpResponseMessage> Customer() => Json(HttpStatusCode.OK, "{\"customer\":{\"id\":7}}");
        private static Task<HttpResponseMessage> Subscription() => Json(HttpStatusCode.OK, "{\"subscription\":{\"id\":12,\"state\":\"active\",\"product_price_in_cents\":2900,\"product\":{\"handle\":\"plan\",\"name\":\"Plan\"}}}");
        private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
    }
}
