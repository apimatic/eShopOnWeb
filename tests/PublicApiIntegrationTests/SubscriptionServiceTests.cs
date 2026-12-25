using System;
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
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutRepeatingEitherWrite()
    {
        var handler = new BillingHandler { FailAfterWrites = true };
        var root = new InMemoryDatabaseRoot();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), root).Options;
        using var db = new AppIdentityDbContext(options);
        var service = Service(db, handler);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.invalid" };

        var first = await service.Subscribe(user, "pro", CancellationToken.None);
        var second = await service.Subscribe(user, "pro", CancellationToken.None);

        Assert.AreEqual(456, first.Id);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task SimultaneousEnrollmentClaimsAllowOnlyOneProviderWrite()
    {
        var handler = new BillingHandler { DelayWrites = true };
        var root = new InMemoryDatabaseRoot();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), root).Options;
        using var db1 = new AppIdentityDbContext(options);
        using var db2 = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "user-2", Email = "shopper@example.invalid" };
        var first = Service(db1, handler).Subscribe(user, "pro", CancellationToken.None);
        var second = Service(db2, handler).Subscribe(user, "pro", CancellationToken.None);
        async Task IgnorePending(Task<SubscriptionDto> task)
        {
            try { await task; }
            catch (BillingPendingException) { }
        }
        await Task.WhenAll(IgnorePending(first), IgnorePending(second));
        using var db3 = new AppIdentityDbContext(options);
        var result = await Service(db3, handler).Subscribe(user, "pro", CancellationToken.None);
        Assert.AreEqual(456, result.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnconfirmedWriteKeepsItsClaimUntilProviderCanConfirmIt()
    {
        var handler = new BillingHandler { FailAfterWrites = true, HideSubscription = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new AppIdentityDbContext(options);
        var service = Service(db, handler);
        var user = new ApplicationUser { Id = "user-3", Email = "shopper@example.invalid" };
        await Assert.ThrowsExceptionAsync<BillingPendingException>(
            () => service.Subscribe(user, "pro", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(
            () => service.Subscribe(user, "pro", CancellationToken.None));
        Assert.AreEqual(1, handler.SubscriptionWrites);
        handler.HideSubscription = false;
        var resolved = await service.Subscribe(user, "pro", CancellationToken.None);
        Assert.AreEqual(456, resolved.Id);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnofferedPlanNeverReachesAWrite()
    {
        var handler = new BillingHandler();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new AppIdentityDbContext(options);
        var service = Service(db, handler);
        var user = new ApplicationUser { Id = "user-4", Email = "shopper@example.invalid" };
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(
            () => service.Subscribe(user, "not-offered", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    private static SubscriptionService Service(AppIdentityDbContext db, BillingHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        return new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db,
            NullLogger<SubscriptionService>.Instance);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private int _customers;
        private int _subscriptions;
        public int CustomerWrites => _customers;
        public int SubscriptionWrites => _subscriptions;
        public bool FailAfterWrites { get; set; }
        public bool DelayWrites { get; set; }
        public bool HideSubscription { get; set; }
        private volatile bool _customerExists;
        private volatile bool _subscriptionExists;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/site.json")) return Json("{\"site\":{\"currency\":\"USD\"}}");
            if (path.Contains("/product_families/"))
                return Json("[{\"product\":{\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                Interlocked.Increment(ref _customers);
                if (DelayWrites) await Task.Delay(150, ct);
                _customerExists = true;
                if (FailAfterWrites) throw new HttpRequestException("Connection lost after customer write");
                return Json("{\"customer\":{\"id\":123}}");
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
                return _customerExists ? Json("{\"customer\":{\"id\":123}}") : Json("{}", HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                Interlocked.Increment(ref _subscriptions);
                if (DelayWrites) await Task.Delay(150, ct);
                _subscriptionExists = true;
                if (FailAfterWrites) throw new HttpRequestException("Connection lost after subscription write");
                return Subscription();
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
                return _subscriptionExists && !HideSubscription ? Subscription() : Json("{}", HttpStatusCode.NotFound);
            throw new InvalidOperationException("Unexpected provider request.");
        }

        private static HttpResponseMessage Subscription() => Json("{\"subscription\":{\"id\":456,\"product\":{\"handle\":\"pro\",\"name\":\"Pro\"},\"product_price_in_cents\":29900,\"state\":\"active\"}}");
        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
