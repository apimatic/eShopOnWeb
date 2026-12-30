using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    private static readonly ApplicationUser User = new() { Id = "test-user", UserName = "shopper", Email = "shopper@example.test" };

    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task LostWriteResponseIsReconciledWithoutResending(bool loseCustomer, bool loseSubscription)
    {
        var handler = new BillingHandler { LoseCustomerResponse = loseCustomer, LoseSubscriptionResponse = loseSubscription };
        using var db = Database(Guid.NewGuid().ToString());
        var service = Service(db, handler);
        var result = await service.Subscribe(User, "offered-plan", CancellationToken.None);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        var repeated = await service.MySubscriptions(User, CancellationToken.None);
        Assert.AreEqual(42, repeated[0].Id);
    }

    [TestMethod]
    public async Task ConcurrentRequestsDoNotSendTwoCustomerOrSubscriptionWrites()
    {
        var handler = new BillingHandler { PauseCustomerWrite = true };
        var database = Guid.NewGuid().ToString();
        using var firstDb = Database(database);
        using var secondDb = Database(database);
        var first = Service(firstDb, handler).Subscribe(User, "offered-plan", CancellationToken.None);
        await handler.CustomerWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(secondDb, handler).Subscribe(User, "offered-plan", CancellationToken.None));
        }
        finally { handler.ReleaseCustomerWrite.TrySetResult(true); }
        Assert.AreEqual(42, (await first).Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnknownWriteStaysClaimedUntilProviderMakesItVisible(bool customerWrite)
    {
        var handler = new BillingHandler
        {
            LoseCustomerResponse = customerWrite,
            LoseSubscriptionResponse = !customerWrite,
            HideCustomer = customerWrite,
            HideSubscription = !customerWrite
        };
        var database = Guid.NewGuid().ToString();
        using (var db = Database(database))
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(db, handler).Subscribe(User, "offered-plan", CancellationToken.None));
        using (var db = Database(database))
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(db, handler).Subscribe(User, "offered-plan", CancellationToken.None));
        handler.HideCustomer = false;
        handler.HideSubscription = false;
        using (var db = Database(database))
        {
            await Service(db, handler).ReconcilePending(null, CancellationToken.None);
            Assert.AreEqual(0, await db.BillingClaims.CountAsync(x => x.ProviderId == null));
        }
        using (var db = Database(database))
            Assert.AreEqual(42, (await Service(db, handler).Subscribe(User, "offered-plan", CancellationToken.None)).Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnofferedPlanNeverReachesProviderWrites()
    {
        var handler = new BillingHandler();
        using var db = Database(Guid.NewGuid().ToString());
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => Service(db, handler).Subscribe(User, "other-plan", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DefinitivelyRejectedWriteReleasesItsClaim(bool customerWrite)
    {
        var handler = new BillingHandler { RejectCustomer = customerWrite, RejectSubscription = !customerWrite };
        var database = Guid.NewGuid().ToString();
        using (var db = Database(database))
        {
            try
            {
                await Service(db, handler).Subscribe(User, "offered-plan", CancellationToken.None);
                Assert.Fail("The provider should reject this write.");
            }
            catch (ApiException ex) { Assert.AreEqual(HttpStatusCode.Unauthorized, ex.StatusCode); }
        }
        handler.RejectCustomer = false;
        handler.RejectSubscription = false;
        using (var db = Database(database))
            Assert.AreEqual(42, (await Service(db, handler).Subscribe(User, "offered-plan", CancellationToken.None)).Id);
        Assert.AreEqual(customerWrite ? 2 : 1, handler.CustomerWrites);
        Assert.AreEqual(customerWrite ? 1 : 2, handler.SubscriptionWrites);
    }

    private static AppIdentityDbContext Database(string name) => new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(name).Options);

    private static SubscriptionBillingService Service(AppIdentityDbContext db, BillingHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 0 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler, false), options);
        return new(client, new BillingConfiguration { Subdomain = "test", ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionBillingService>.Instance);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseCustomerResponse { get; init; }
        public bool LoseSubscriptionResponse { get; init; }
        public bool PauseCustomerWrite { get; init; }
        public bool HideCustomer { get; set; }
        public bool HideSubscription { get; set; }
        public bool RejectCustomer { get; set; }
        public bool RejectSubscription { get; set; }
        public int CustomerWrites;
        public int SubscriptionWrites;
        private bool _customerExists;
        private bool _subscriptionExists;
        public TaskCompletionSource<bool> CustomerWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseCustomerWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families/")) return Json(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"offered-plan\",\"name\":\"Offered\",\"price_in_cents\":100}}]");
            if (path == "/customers/lookup.json") return _customerExists && !HideCustomer ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":12}}") : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerWrites);
                if (RejectCustomer) return Json(HttpStatusCode.Unauthorized, "{}");
                CustomerWriteStarted.TrySetResult(true);
                if (PauseCustomerWrite) await ReleaseCustomerWrite.Task.WaitAsync(ct);
                _customerExists = true;
                if (LoseCustomerResponse) throw new HttpRequestException("Connection lost after customer was created");
                return Json(HttpStatusCode.Created, "{\"customer\":{\"id\":12}}");
            }
            if (path == "/subscriptions/lookup.json") return _subscriptionExists && !HideSubscription ? Json(HttpStatusCode.OK, Subscription) : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionWrites);
                if (RejectSubscription) return Json(HttpStatusCode.Unauthorized, "{}");
                _subscriptionExists = true;
                if (LoseSubscriptionResponse) throw new HttpRequestException("Connection lost after subscription was created");
                return Json(HttpStatusCode.Created, Subscription);
            }
            if (path == "/customers/12/subscriptions.json") return Json(HttpStatusCode.OK, "[" + Subscription + "]");
            return Json(HttpStatusCode.NotFound, "{}");
        }

        private const string Subscription = "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":100,\"product\":{\"handle\":\"offered-plan\"}}}";
        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
