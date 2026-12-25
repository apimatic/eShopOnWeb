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
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public async Task LegacySiteUsesInvoiceCollection()
    {
        var handler = new LostResponsesHandler { RelationshipInvoicingEnabled = false };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(http, options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(dbOptions);
        var user = new ApplicationUser { Id = "shopper-4", UserName = "shopper", Email = "shopper@example.invalid" };
        var result = await new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db)
            .Subscribe(user, "pro", CancellationToken.None);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MissingLookupAfterLostResponseKeepsClaimAndDoesNotResend()
    {
        var handler = new LostResponsesHandler { MissingLookups = true };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(http, options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var user = new ApplicationUser { Id = "shopper-3", UserName = "shopper", Email = "shopper@example.invalid" };
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        await using (var db = new AppIdentityDbContext(dbOptions))
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => new SubscriptionService(client, settings, db).Subscribe(user, "pro", CancellationToken.None));
        await using (var db = new AppIdentityDbContext(dbOptions))
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => new SubscriptionService(client, settings, db).Subscribe(user, "pro", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentFirstSignupClaimsCustomerBeforeCallingProvider()
    {
        var handler = new BlockingCustomerHandler();
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(http, options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var user = new ApplicationUser { Id = "shopper-2", UserName = "shopper", Email = "shopper@example.invalid" };
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        await using var firstDb = new AppIdentityDbContext(dbOptions);
        await using var secondDb = new AppIdentityDbContext(dbOptions);
        var first = new SubscriptionService(client, settings, firstDb).Subscribe(user, "pro", CancellationToken.None);
        await handler.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() =>
                new SubscriptionService(client, settings, secondDb).Subscribe(user, "pro", CancellationToken.None));
        }
        finally { handler.AllowCustomer.SetResult(true); }
        var result = await first;
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostWriteResponsesAreReconciledWithoutRepeatingWrites()
    {
        var handler = new LostResponsesHandler();
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(http, options);
        var root = new InMemoryDatabaseRoot();
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), root).Options;
        var user = new ApplicationUser { Id = "shopper-1", UserName = "shopper", Email = "shopper@example.invalid" };
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };

        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var service = new SubscriptionService(client, settings, db);
            var result = await service.Subscribe(user, "pro", CancellationToken.None);
            Assert.AreEqual(42, result.Id);
        }
        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var service = new SubscriptionService(client, settings, db);
            var result = await service.Subscribe(user, "pro", CancellationToken.None);
            Assert.AreEqual(42, result.Id);
        }
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.IsTrue(handler.CustomerLookups >= 2);
        Assert.IsTrue(handler.SubscriptionLookups >= 2);
    }

    private sealed class LostResponsesHandler : HttpMessageHandler
    {
        public bool MissingLookups { get; init; }
        public bool RelationshipInvoicingEnabled { get; init; } = true;
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public int CustomerLookups { get; private set; }
        public int SubscriptionLookups { get; private set; }
        private string? _customerReference;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json")
                return Json(JsonSerializer.Serialize(new { site = new { currency = "USD", relationship_invoicing_enabled = RelationshipInvoicingEnabled } }));
            if (path.Contains("/product_families/"))
                return Json("[{\"product\":{\"id\":1,\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900}}]");
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                CustomerWrites++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                throw new HttpRequestException("response lost after customer creation");
            }
            if (path == "/customers/lookup.json")
            {
                CustomerLookups++;
                if (MissingLookups) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Json(JsonSerializer.Serialize(new { customer = new { id = 17, reference = _customerReference } }));
            }
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                SubscriptionWrites++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _subscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                Assert.AreEqual(RelationshipInvoicingEnabled ? "remittance" : "invoice", body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
                throw new HttpRequestException("response lost after subscription creation");
            }
            if (path == "/subscriptions/lookup.json")
            {
                SubscriptionLookups++;
                return Json(JsonSerializer.Serialize(new { subscription = new { id = 42, reference = _subscriptionReference, state = "active", product_price_in_cents = 29900, product = new { handle = "pro", name = "Pro" } } }));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class BlockingCustomerHandler : HttpMessageHandler
    {
        public TaskCompletionSource<bool> CustomerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.Contains("/product_families/")) return Json("[{\"product\":{\"handle\":\"pro\"}}]");
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                CustomerWrites++;
                CustomerStarted.SetResult(true);
                await AllowCustomer.Task.WaitAsync(ct);
                return Json("{\"customer\":{\"id\":17}}");
            }
            if (path == "/customers/lookup.json") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                SubscriptionWrites++;
                return Json("{\"subscription\":{\"id\":42,\"state\":\"active\"}}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
