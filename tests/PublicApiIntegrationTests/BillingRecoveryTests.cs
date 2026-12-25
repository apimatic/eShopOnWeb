using System;
using System.Collections.Generic;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class BillingRecoveryTests
{
    [TestMethod]
    public async Task UsesConfiguredBaseUrlOverride()
    {
        var handler = new ProviderStub();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-only", ["Maxio:Subdomain"] = "not-used",
            ["Maxio:ProductFamilyHandle"] = "family", ["Maxio:BaseUrl"] = "https://override.invalid"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddBilling(config, sandboxOnly: true);
        services.AddHttpClient("maxio").ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var plans = await scope.ServiceProvider.GetRequiredService<BillingService>().GetPlans(CancellationToken.None);
        Assert.AreEqual("override.invalid", handler.LastHost);
        Assert.AreEqual("basic", plans.Plans[0].Handle);
    }

    [TestMethod]
    public async Task RejectsPlanOutsideConfiguredFamilyBeforeAnyWrite()
    {
        var handler = new ProviderStub();
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = new ApplicationUser { Id = "u3", UserName = "demo@example.test", Email = "demo@example.test" };
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => Service(handler, db).Subscribe(user, "other", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DevelopmentRejectsNonTestSiteBeforeAnyWrite()
    {
        var handler = new ProviderStub { SiteIsTest = false };
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = new ApplicationUser { Id = "u4", UserName = "demo@example.test", Email = "demo@example.test" };
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Service(handler, db).Subscribe(user, "basic", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutResendingEitherWrite()
    {
        var handler = new ProviderStub { LoseCustomerResponse = true, LoseSubscriptionResponse = true };
        var root = new InMemoryDatabaseRoot();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString(), root).Options;
        using var db = new AppIdentityDbContext(options);
        var service = Service(handler, db);
        var user = new ApplicationUser { Id = "u1", UserName = "demo@example.test", Email = "demo@example.test" };
        Assert.IsTrue((await service.Subscribe(user, "basic", CancellationToken.None)).Pending);
        Assert.AreEqual(1, await service.ReconcilePending(0, CancellationToken.None));
        Assert.IsTrue((await service.Subscribe(user, "basic", CancellationToken.None)).Pending);
        Assert.AreEqual(1, await service.ReconcilePending(0, CancellationToken.None));
        var result = await service.Subscribe(user, "basic", CancellationToken.None);
        Assert.IsFalse(result.Pending);
        Assert.AreEqual(2, result.Subscription!.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesClaimBeforeWritingCustomer()
    {
        var handler = new ProviderStub { BlockCustomer = true };
        var root = new InMemoryDatabaseRoot();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString(), root).Options;
        using var db1 = new AppIdentityDbContext(options);
        using var db2 = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "u2", UserName = "demo@example.test", Email = "demo@example.test" };
        var first = Service(handler, db1).Subscribe(user, "basic", CancellationToken.None);
        await handler.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await Service(handler, db2).Subscribe(user, "basic", CancellationToken.None);
        Assert.IsTrue(second.Pending);
        handler.ReleaseCustomer.SetResult(true);
        Assert.IsFalse((await first).Pending);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private static BillingService Service(ProviderStub handler, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
            Timeout = TimeSpan.FromSeconds(5)
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        settings.SetSandboxOnly(true);
        return new BillingService(new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options), settings, db, NullLogger<BillingService>.Instance);
    }

    private sealed class ProviderStub : HttpMessageHandler
    {
        public bool LoseCustomerResponse, LoseSubscriptionResponse, BlockCustomer;
        public bool SiteIsTest = true;
        public int CustomerWrites, SubscriptionWrites;
        public string? LastHost;
        public TaskCompletionSource<bool> CustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseCustomer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _customerReference, _subscriptionReference;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            LastHost = request.RequestUri.Host;
            if (path == "/site.json") return Json(JsonSerializer.Serialize(new { site = new { currency = "USD", relationship_invoicing_enabled = true, test = SiteIsTest } }));
            if (path == "/product_families.json") return Json("[{\"product_family\":{\"id\":1,\"handle\":\"family\"}}]");
            if (path == "/product_families/1/products.json") return Json("[{\"product\":{\"id\":2,\"name\":\"Basic\",\"handle\":\"basic\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerWrites);
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                CustomerStarted.TrySetResult(true);
                if (BlockCustomer) await ReleaseCustomer.Task.WaitAsync(ct);
                _customerReference = reference;
                if (LoseCustomerResponse) throw new HttpRequestException("Simulated lost customer response");
                return Customer();
            }
            if (path == "/customers/lookup.json") return _customerReference is null ? Json("{}", HttpStatusCode.NotFound) : Customer();
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionWrites);
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                _subscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                if (LoseSubscriptionResponse) throw new HttpRequestException("Simulated lost subscription response");
                return Subscription();
            }
            if (path == "/subscriptions/lookup.json") return _subscriptionReference is null ? Json("{}", HttpStatusCode.NotFound) : Subscription();
            return Json("{}", HttpStatusCode.NotFound);
        }
        private HttpResponseMessage Customer() => Json(JsonSerializer.Serialize(new { customer = new { id = 1, reference = _customerReference } }));
        private HttpResponseMessage Subscription() => Json(JsonSerializer.Serialize(new { subscription = new { id = 2, reference = _subscriptionReference, customer = new { id = 1 }, product = new { handle = "basic", name = "Basic" }, state = "active", product_price_in_cents = 100 } }));
        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
