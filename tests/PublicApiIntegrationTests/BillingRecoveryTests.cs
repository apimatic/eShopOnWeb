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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class BillingRecoveryTests
{
    [TestMethod]
    public void SqlMigrationIncludesDurableClaimTable()
    {
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options;
        using var db = new CatalogContext(dbOptions);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [BillingClaims]");
        StringAssert.Contains(script, "[Resolved] bit NOT NULL");
    }

    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task LostWriteResponseIsReconciledWithoutASecondWrite(bool loseCustomerResponse, bool loseSubscriptionResponse)
    {
        var handler = new BillingHandler { LoseCustomerResponse = loseCustomerResponse, LoseSubscriptionResponse = loseSubscriptionResponse };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db);
        var user = new ApplicationUser { Id = "user-1", UserName = "shopper", Email = "shopper@example.test" };

        var created = await service.Subscribe(user, "pro", CancellationToken.None);
        var repeated = await service.Subscribe(user, "pro", CancellationToken.None);

        Assert.AreEqual(42, created.Id);
        Assert.AreEqual(created.Id, repeated.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.Resolved));
    }

    [TestMethod]
    public async Task PendingWriteIsReconciledByTheBackgroundPass()
    {
        var handler = new BillingHandler { LoseSubscriptionResponse = true, FailSubscriptionLookupOnce = true };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db);
        var user = new ApplicationUser { Id = "user-1", UserName = "shopper", Email = "shopper@example.test" };

        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "pro", CancellationToken.None));
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(c => !c.Resolved));
        await service.ReconcilePending(CancellationToken.None);
        Assert.AreEqual(0, await db.BillingClaims.CountAsync(c => !c.Resolved));
        var result = await service.Subscribe(user, "pro", CancellationToken.None);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentSubscriptionsMakeOnlyOneProviderWrite()
    {
        var handler = new BillingHandler { CustomerExists = true, HoldSubscription = true };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var firstDb = new CatalogContext(dbOptions);
        await using var secondDb = new CatalogContext(dbOptions);
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        var first = new SubscriptionService(client, settings, firstDb);
        var second = new SubscriptionService(client, settings, secondDb);
        var user = new ApplicationUser { Id = "user-1", UserName = "shopper", Email = "shopper@example.test" };

        var initial = first.Subscribe(user, "pro", CancellationToken.None);
        await handler.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => second.Subscribe(user, "pro", CancellationToken.None));
            Assert.AreEqual(1, handler.SubscriptionWrites);
        }
        finally { handler.AllowSubscription.SetResult(true); }
        Assert.AreEqual(42, (await initial).Id);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseCustomerResponse, LoseSubscriptionResponse, FailSubscriptionLookupOnce;
        public bool CustomerExists { set => _customer = value; }
        public bool HoldSubscription;
        public TaskCompletionSource<bool> SubscriptionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CustomerWrites, SubscriptionWrites;
        private bool _customer, _subscription;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.Contains("product_families")) return Json("[{\"product\":{\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") return _customer ? Json("{\"customer\":{\"id\":7}}") : Missing();
            if (path == "/subscriptions/lookup.json")
            {
                if (_subscription && FailSubscriptionLookupOnce)
                {
                    FailSubscriptionLookupOnce = false;
                    throw new HttpRequestException("Simulated lookup outage");
                }
                return _subscription ? Subscription() : Missing();
            }
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                _customer = true;
                if (LoseCustomerResponse) throw new HttpRequestException("Simulated lost customer response");
                return Json("{\"customer\":{\"id\":7}}");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                _subscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                if (HoldSubscription)
                {
                    SubscriptionStarted.TrySetResult(true);
                    await AllowSubscription.Task.WaitAsync(token);
                }
                _subscription = true;
                if (LoseSubscriptionResponse) throw new HttpRequestException("Simulated lost subscription response");
                return Subscription();
            }
            throw new InvalidOperationException("Unexpected mock request: " + path);
        }
        private HttpResponseMessage Subscription() => Json("{\"subscription\":{\"id\":42,\"reference\":\"" + _subscriptionReference + "\",\"state\":\"active\",\"product_price_in_cents\":29900,\"product\":{\"handle\":\"pro\",\"name\":\"Pro\"}}}");
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };
    }
}
