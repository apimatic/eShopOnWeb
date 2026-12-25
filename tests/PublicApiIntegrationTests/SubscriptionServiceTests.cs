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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public async Task ReconcilesBothWritesWhenTheConnectionFailsAfterProviderAcceptsThem()
    {
        var handler = new BillingHandler { FailCustomer = true, FailSubscription = true };
        var service = CreateService(handler, Guid.NewGuid().ToString());
        var result = await service.Subscribe(User(), "plan", CancellationToken.None);
        Assert.AreEqual(55, result.Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
        Assert.AreEqual("active", result.State);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCannotSendTwoCustomerOrSubscriptionCreates()
    {
        var handler = new BillingHandler { HoldSubscription = true };
        var database = Guid.NewGuid().ToString();
        var first = CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None);
        await handler.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() =>
                CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None));
        }
        finally { handler.ReleaseSubscription.TrySetResult(); }
        Assert.AreEqual(55, (await first).Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsPlanOutsideConfiguredFamilyWithoutCreatingAnything()
    {
        var handler = new BillingHandler();
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() =>
            CreateService(handler, Guid.NewGuid().ToString()).Subscribe(User(), "other", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerPosts);
        Assert.AreEqual(0, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DefiniteValidationFailureReleasesTheClaim()
    {
        var handler = new BillingHandler { RejectSubscription = true };
        var database = Guid.NewGuid().ToString();
        await Assert.ThrowsExceptionAsync<BillingRejectedException>(() =>
            CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None));
        Assert.AreEqual(55, (await CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None)).Id);
        Assert.AreEqual(2, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ActionRequiredResponseDoesNotPermitASecondWrite()
    {
        var handler = new BillingHandler { NeedsAction = true };
        var database = Guid.NewGuid().ToString();
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() =>
            CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() =>
            CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task BackgroundReconciliationFindsAnInitiallyInvisibleWrite()
    {
        var handler = new BillingHandler { FailSubscription = true, HideSubscription = true };
        var database = Guid.NewGuid().ToString();
        var service = CreateService(handler, database);
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(User(), "plan", CancellationToken.None));
        handler.HideSubscription = false;
        await CreateService(handler, database).ReconcilePending(CancellationToken.None);
        Assert.AreEqual(55, (await CreateService(handler, database).Subscribe(User(), "plan", CancellationToken.None)).Id);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    private static ApplicationUser User() => new() { Id = "user-1", UserName = "user@example.test", Email = "user@example.test" };
    private static SubscriptionService CreateService(BillingHandler handler, string dbName)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var sdk = new MaxioAdvancedBillingClient(new HttpClient(handler, false), options);
        var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(dbName).Options);
        return new SubscriptionService(sdk, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionService>.Instance);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool FailCustomer, FailSubscription, HoldSubscription, RejectSubscription, NeedsAction, HideSubscription;
        public int CustomerPosts, SubscriptionPosts;
        public readonly TaskCompletionSource SubscriptionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _customerExists, _subscriptionExists;
        private string _subscriptionReference = "";
        private const string Product = "{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json(HttpStatusCode.OK, "[{\"product\":" + Product + "}]");
            if (path.EndsWith("/customers/lookup.json"))
                return _customerExists ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":42}}") : Json(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerPosts);
                _customerExists = true;
                if (FailCustomer) { FailCustomer = false; throw new HttpRequestException("connection lost after commit"); }
                return Json(HttpStatusCode.Created, "{\"customer\":{\"id\":42}}");
            }
            if (path.EndsWith("/subscriptions/lookup.json"))
                return _subscriptionExists && !HideSubscription ? Json(HttpStatusCode.OK, Subscription()) : Json(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionPosts);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                _subscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString()!;
                Assert.AreEqual("remittance", body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
                if (RejectSubscription) { RejectSubscription = false; return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"invalid plan settings\"]}"); }
                if (NeedsAction) return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"authentication required\"],\"action_link\":\"https://example.test/action\"}");
                SubscriptionStarted.TrySetResult();
                if (HoldSubscription) await ReleaseSubscription.Task.WaitAsync(ct);
                _subscriptionExists = true;
                if (FailSubscription) { FailSubscription = false; throw new HttpRequestException("connection lost after commit"); }
                return Json(HttpStatusCode.Created, Subscription());
            }
            throw new InvalidOperationException("Unexpected request " + path);
        }
        private string Subscription() => "{\"subscription\":{\"id\":55,\"reference\":\"" + _subscriptionReference + "\",\"state\":\"active\",\"current_billing_amount_in_cents\":2900,\"product\":" + Product + "}}";
        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
