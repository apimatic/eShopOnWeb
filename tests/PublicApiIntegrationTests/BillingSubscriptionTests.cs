using System;
using System.Net;
using System.Net.Http;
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
public class BillingSubscriptionTests
{
    [TestMethod]
    public async Task ConcurrentRequestsSendOneWriteAndRetryReturnsSameSubscription()
    {
        var handler = new BillingHandler { WaitForRelease = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        var first = Service(handler, db1);
        var second = Service(handler, db2);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };

        var pending = first.Subscribe(user, "pro", CancellationToken.None);
        await handler.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => second.Subscribe(user, "pro", CancellationToken.None));
        handler.Release.TrySetResult(true);
        var created = await pending;
        var repeated = await second.Subscribe(user, "pro", CancellationToken.None);

        Assert.AreEqual(99, created.Id);
        Assert.AreEqual(created.Id, repeated.Id);
        Assert.AreEqual(1, handler.Writes);
    }

    [TestMethod]
    public async Task LostResponseIsReconciledWithoutAnotherWrite()
    {
        var handler = new BillingHandler { LoseResponse = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException>(
            () => Service(handler, db1).Subscribe(user, "pro", CancellationToken.None));
        var recovered = await Service(handler, db2).Subscribe(user, "pro", CancellationToken.None);
        Assert.AreEqual(99, recovered.Id);
        Assert.AreEqual(1, handler.Writes);
    }

    [TestMethod]
    public async Task UnresolvedWriteIsNotResent()
    {
        var handler = new BillingHandler { LoseResponse = true, HideCreated = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException>(
            () => Service(handler, db1).Subscribe(user, "pro", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(
            () => Service(handler, db2).Subscribe(user, "pro", CancellationToken.None));
        Assert.AreEqual(1, handler.Writes);
    }

    [TestMethod]
    public async Task UnlistedPlanNeverReachesProviderWrite()
    {
        var handler = new BillingHandler();
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new CatalogContext(options);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => Service(handler, db).Subscribe(user, "other", CancellationToken.None));
        Assert.AreEqual(0, handler.Writes);
    }

    private static SubscriptionService Service(BillingHandler handler, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://billing.example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler, false), options);
        return new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool WaitForRelease { get; init; }
        public bool LoseResponse { get; init; }
        public bool HideCreated { get; init; }
        public int Writes;
        private volatile bool _created;
        public TaskCompletionSource<bool> WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private const string Subscription = "{\"subscription\":{\"id\":99,\"reference\":\"subscription:user-1:pro\",\"customer\":{\"id\":42},\"product\":{\"handle\":\"pro\",\"name\":\"Pro\"},\"product_price_in_cents\":29900,\"state\":\"active\"}}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/product_families/", StringComparison.Ordinal))
                return Reply(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"name\":\"Pro\",\"handle\":\"pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") return Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":42,\"reference\":\"eshop-user:user-1\"}}");
            if (path == "/subscriptions/lookup.json") return _created && !HideCreated ? Reply(HttpStatusCode.OK, Subscription) : Reply(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Writes);
                WriteStarted.TrySetResult(true);
                if (WaitForRelease) await Release.Task.WaitAsync(ct);
                _created = true;
                if (LoseResponse) throw new HttpRequestException("response lost");
                return Reply(HttpStatusCode.Created, Subscription);
            }
            return Reply(HttpStatusCode.NotFound, "{}");
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
