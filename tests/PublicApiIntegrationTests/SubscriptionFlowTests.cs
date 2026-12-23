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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionFlowTests
{
    private static readonly ApplicationUser User = new() { Id = "test-user", Email = "test@example.invalid" };
    private static readonly MaxioSettings Settings = new() { ApiKey = "test", Subdomain = "sandbox", ProductFamilyHandle = "family" };

    private static MaxioAdvancedBillingClient Client(HttpMessageHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://billing.example.invalid";
        return new MaxioAdvancedBillingClient(new HttpClient(handler), options);
    }

    private static SubscriptionService Service(MaxioAdvancedBillingClient client, DbContextOptions<AppIdentityDbContext> dbOptions)
        => new(client, Settings, new AppIdentityDbContext(dbOptions), NullLogger<SubscriptionService>.Instance);

    [TestMethod]
    public void IdentityMigrationGeneratesTheDurableClaimTable()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseSqlServer("Server=localhost;Database=MigrationScriptOnly;Integrated Security=true;TrustServerCertificate=true").Options;
        using var context = new AppIdentityDbContext(options);
        var script = context.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [BillingClaims]");
        StringAssert.Contains(script, "PK_BillingClaims");
    }

    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutRepeatingEitherWrite()
    {
        var handler = new BillingHandler { LoseWriteResponses = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var client = Client(handler);
        var service = Service(client, options);
        var first = await service.Subscribe(User, "pro", CancellationToken.None);
        var repeat = await Service(client, options).Subscribe(User, "pro", CancellationToken.None);
        Assert.AreEqual(202, first.Subscription?.Id);
        Assert.AreEqual(first.Subscription?.Id, repeat.Subscription?.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PendingWriteIsReconciledOnLaterSweep(bool hideCustomer)
    {
        var handler = new BillingHandler { LoseWriteResponses = true, HideCustomer = hideCustomer, HideSubscription = !hideCustomer };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var client = Client(handler);
        var pending = await Service(client, options).Subscribe(User, "pro", CancellationToken.None);
        Assert.IsNull(pending.Subscription);
        handler.HideCustomer = false;
        handler.HideSubscription = false;
        await Service(client, options).ReconcilePending(CancellationToken.None);
        var result = await Service(client, options).Subscribe(User, "pro", CancellationToken.None);
        Assert.AreEqual(202, result.Subscription?.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCannotBothCreateTheCustomerOrSubscription()
    {
        var handler = new BillingHandler { PauseCustomerWrite = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var client = Client(handler);
        var first = Service(client, options).Subscribe(User, "pro", CancellationToken.None);
        await handler.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await Service(client, options).Subscribe(User, "pro", CancellationToken.None);
        Assert.IsNull(second.Subscription);
        handler.ContinueCustomer.TrySetResult();
        var completed = await first;
        Assert.AreEqual(202, completed.Subscription?.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseWriteResponses { get; init; }
        public bool PauseCustomerWrite { get; init; }
        public bool HideCustomer { get; set; }
        public bool HideSubscription { get; set; }
        public int CustomerWrites;
        public int SubscriptionWrites;
        public readonly TaskCompletionSource CustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ContinueCustomer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _customer;
        private volatile bool _subscription;
        private const string Customer = "{\"customer\":{\"id\":101}}";
        private const string Subscription = "{\"subscription\":{\"id\":202,\"product\":{\"handle\":\"pro\",\"name\":\"Pro\"},\"product_price_in_cents\":29900,\"state\":\"active\"}}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/site.json")) return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.Contains("product_families")) return Json("[{\"product\":{\"handle\":\"pro\",\"price_in_cents\":29900}}]");
            if (path.EndsWith("/customers/lookup.json")) return _customer && !HideCustomer ? Json(Customer) : Json("{}", HttpStatusCode.NotFound);
            if (path.EndsWith("/subscriptions/lookup.json")) return _subscription && !HideSubscription ? Json(Subscription) : Json("{}", HttpStatusCode.NotFound);
            if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerWrites);
                CustomerStarted.TrySetResult();
                if (PauseCustomerWrite) await ContinueCustomer.Task.WaitAsync(ct);
                _customer = true;
                if (LoseWriteResponses) throw new HttpRequestException("simulated lost customer response");
                return Json(Customer);
            }
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionWrites);
                _subscription = true;
                if (LoseWriteResponses) throw new HttpRequestException("simulated lost subscription response");
                return Json(Subscription);
            }
            throw new InvalidOperationException("Unexpected test request: " + path);
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
