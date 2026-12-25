using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionFlowTests
{
    private static readonly SubscribeRequest Request = new("gold", "Example", "Shopper", true);
    private static ApplicationUser User() => new() { Id = "local-user", Email = "shopper@example.invalid" };
    private static DbContextOptions<CatalogContext> Options() => new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static SubscriptionService Service(CatalogContext db, IMaxioBilling billing) =>
        new(new BillingClaimStore(db), billing, NullLogger<SubscriptionService>.Instance);

    [TestMethod]
    public async Task ConsentAndKnownSandboxArchitectureAreRequiredBeforeWrites()
    {
        var options = Options();
        var fake = new FakeBilling();
        await using var db = new CatalogContext(options);
        var service = new SubscriptionService(new BillingClaimStore(db), fake, NullLogger<SubscriptionService>.Instance, new DevelopmentEnvironment());
        await Assert.ThrowsExceptionAsync<SubscriptionInputException>(() => service.SubscribeAsync(User(), Request with { AcceptInvoice = false }, CancellationToken.None));
        fake.Site = new BillingSite(null, true);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.SubscribeAsync(User(), Request, CancellationToken.None));
        fake.Site = new BillingSite(true, false);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.SubscribeAsync(User(), Request, CancellationToken.None));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.ListPlansAsync(1, CancellationToken.None));
        Assert.AreEqual(0, fake.PlanReads);
        fake.Site = new BillingSite(true, null);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.SubscribeAsync(User(), Request, CancellationToken.None));
        Assert.AreEqual(0, fake.CustomerWrites);
        Assert.AreEqual(0, fake.SubscriptionWrites);
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [TestMethod]
    public async Task DoubleClickClaimsBeforeEitherProviderWrite()
    {
        var options = Options();
        var fake = new FakeBilling { HoldCustomer = true };
        await using var db1 = new CatalogContext(options);
        await using var db2 = new CatalogContext(options);
        var first = Service(db1, fake).SubscribeAsync(User(), Request, CancellationToken.None);
        await fake.CustomerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await Service(db2, fake).SubscribeAsync(User(), Request, CancellationToken.None);
        Assert.AreEqual("pending", second.Status);
        Assert.AreEqual(1, fake.CustomerWrites);
        fake.ReleaseCustomer.TrySetResult();
        Assert.AreEqual("complete", (await first).Status);
        await using var db3 = new CatalogContext(options);
        Assert.AreEqual("complete", (await Service(db3, fake).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        Assert.AreEqual(1, fake.CustomerWrites);
        Assert.AreEqual(0, fake.CustomerReads);
        Assert.AreEqual(1, fake.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickDuringSubscriptionWriteSendsOnlyOneSubscription()
    {
        var options = Options();
        var fake = new FakeBilling { HoldSubscription = true };
        await using var db1 = new CatalogContext(options);
        await using var db2 = new CatalogContext(options);
        var first = Service(db1, fake).SubscribeAsync(User(), Request, CancellationToken.None);
        await fake.SubscriptionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await Service(db2, fake).SubscribeAsync(User(), Request, CancellationToken.None);
        Assert.AreEqual("pending", second.Status);
        Assert.AreEqual(1, fake.CustomerWrites);
        Assert.AreEqual(1, fake.SubscriptionWrites);
        fake.ReleaseSubscription.TrySetResult();
        Assert.AreEqual("complete", (await first).Status);
    }

    [TestMethod]
    public async Task LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending()
    {
        var options = Options();
        var fake = new FakeBilling { LoseCustomerResponse = true, LoseSubscriptionResponse = true };
        await using (var db = new CatalogContext(options))
            Assert.AreEqual("pending", (await Service(db, fake).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        await using (var db = new CatalogContext(options))
            Assert.AreEqual("complete", (await Service(db, fake).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        Assert.AreEqual(1, fake.CustomerWrites);
        Assert.AreEqual(1, fake.SubscriptionWrites);
        await using var verify = new CatalogContext(options);
        Assert.AreEqual(2, await verify.BillingClaims.CountAsync(x => x.State == BillingClaimStore.Complete));
    }

    [TestMethod]
    public async Task RecoveryWorkerSettlesUnknownAfterProviderReturns()
    {
        var options = Options();
        var fake = new FakeBilling { LoseCustomerResponse = true, FailCustomerReads = true };
        await using (var db = new CatalogContext(options))
            Assert.AreEqual("pending", (await Service(db, fake).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        await using (var db = new CatalogContext(options))
        {
            var claim = await db.BillingClaims.SingleAsync();
            claim.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            await db.SaveChangesAsync();
        }
        fake.FailCustomerReads = false;
        var services = new ServiceCollection();
        services.AddScoped(_ => new CatalogContext(options));
        services.AddSingleton<IMaxioBilling>(fake);
        await using var provider = services.BuildServiceProvider();
        var worker = new BillingRecoveryWorker(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingRecoveryWorker>.Instance);
        await worker.SweepAsync(CancellationToken.None);
        await using var verify = new CatalogContext(options);
        var settled = await verify.BillingClaims.SingleAsync();
        Assert.AreEqual(BillingClaimStore.Complete, settled.State);
        Assert.AreEqual(1, fake.CustomerWrites);
    }

    [TestMethod]
    public async Task RecoveryWorkerSettlesUnknownSubscriptionWithoutSecondWrite()
    {
        var options = Options();
        var fake = new FakeBilling { LoseSubscriptionResponse = true, FailSubscriptionReads = true };
        await using (var db = new CatalogContext(options))
            Assert.AreEqual("pending", (await Service(db, fake).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        await using (var db = new CatalogContext(options))
        {
            var claim = await db.BillingClaims.SingleAsync(x => x.Kind == BillingClaimStore.SubscriptionKind);
            claim.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            await db.SaveChangesAsync();
        }
        fake.FailSubscriptionReads = false;
        var services = new ServiceCollection();
        services.AddScoped(_ => new CatalogContext(options));
        services.AddSingleton<IMaxioBilling>(fake);
        await using var provider = services.BuildServiceProvider();
        var worker = new BillingRecoveryWorker(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingRecoveryWorker>.Instance);
        await worker.SweepAsync(CancellationToken.None);
        await using var verify = new CatalogContext(options);
        var settled = await verify.BillingClaims.SingleAsync(x => x.Kind == BillingClaimStore.SubscriptionKind);
        Assert.AreEqual(BillingClaimStore.Complete, settled.State);
        Assert.AreEqual(1, fake.SubscriptionWrites);
    }

    [TestMethod]
    public void SqlServerMigrationContainsDurableCompositeClaimKey()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=unused;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options;
        using var db = new CatalogContext(options);
        var script = db.Database.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [BillingClaims]");
        StringAssert.Contains(script, "PRIMARY KEY ([UserId], [Kind], [ProductHandle])");
        StringAssert.Contains(script, "[LeaseToken]");
    }

    [TestMethod]
    public async Task SocketLossOnBothWritesReconcilesThroughRealSdkWithoutResends()
    {
        var stub = new LostResponseHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "fixture-key", ["Maxio:Subdomain"] = "fixture",
            ["Maxio:ProductFamilyHandle"] = "family", ["Maxio:BaseUrl"] = "https://stub.invalid"
        }).Build();
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddMaxioBilling(config);
        registrations.AddHttpClient(MaxioBillingRegistration.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
        using var provider = registrations.BuildServiceProvider();
        var billing = provider.GetRequiredService<IMaxioBilling>();
        var options = Options();
        await using (var db = new CatalogContext(options))
            Assert.AreEqual("pending", (await Service(db, billing).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        await using (var db = new CatalogContext(options))
            Assert.AreEqual("complete", (await Service(db, billing).SubscribeAsync(User(), Request, CancellationToken.None)).Status);
        Assert.AreEqual(1, stub.CustomerWrites);
        Assert.AreEqual(1, stub.SubscriptionWrites);
    }

    private sealed class LostResponseHandler : HttpMessageHandler
    {
        public int CustomerWrites, SubscriptionWrites;
        private string? _customerReference, _subscriptionReference;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (path.EndsWith("/customers.json", StringComparison.Ordinal))
                {
                    CustomerWrites++;
                    _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    throw new HttpRequestException("Simulated connection loss after customer creation");
                }
                if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
                {
                    SubscriptionWrites++;
                    _subscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                    throw new HttpRequestException("Simulated connection loss after subscription creation");
                }
            }
            string json = path.EndsWith("/site.json", StringComparison.Ordinal)
                ? "{\"site\":{\"relationship_invoicing_enabled\":true,\"test\":true}}"
                : path.EndsWith("/customers/lookup.json", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new { customer = new { id = 1, reference = _customerReference } })
                : path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new { subscription = new { id = 2, reference = _subscriptionReference, customer = new { id = 1 }, product = new { handle = "gold" } } })
                : "[{\"product\":{\"handle\":\"gold\",\"name\":\"Gold\"}}]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FakeBilling : IMaxioBilling
    {
        public int CustomerWrites;
        public int CustomerReads;
        public int PlanReads;
        public int SubscriptionWrites;
        public BillingSite Site = new(true, true);
        public bool HoldCustomer;
        public bool HoldSubscription;
        public bool LoseCustomerResponse;
        public bool LoseSubscriptionResponse;
        public bool FailCustomerReads;
        public bool FailSubscriptionReads;
        public TaskCompletionSource CustomerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SubscriptionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<string, BillingCustomer> _customers = new();
        private readonly ConcurrentDictionary<string, BillingSubscription> _subscriptions = new();

        public Task<PlanPage> ListPlansAsync(int page, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref PlanReads);
            return Task.FromResult(new PlanPage(new[] { new BillingPlan("gold", "Gold", 2900, 1, "month") }, false));
        }
        public Task<BillingSite> GetSiteAsync(CancellationToken cancellationToken) => Task.FromResult(Site);
        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CustomerReads);
            if (FailCustomerReads) throw new BillingProviderException(null, false);
            _customers.TryGetValue(reference, out var customer);
            return Task.FromResult(customer);
        }
        public async Task<BillingCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CustomerWrites);
            CustomerEntered.TrySetResult();
            if (HoldCustomer) await ReleaseCustomer.Task.WaitAsync(cancellationToken);
            var customer = new BillingCustomer(1, reference);
            _customers[reference] = customer;
            if (LoseCustomerResponse) { LoseCustomerResponse = false; throw new BillingProviderException(null, true); }
            return customer;
        }
        public Task<BillingSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
        {
            if (FailSubscriptionReads) throw new BillingProviderException(null, false);
            _subscriptions.TryGetValue(reference, out var subscription);
            return Task.FromResult(subscription);
        }
        public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, bool relationshipInvoicing, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SubscriptionWrites);
            SubscriptionEntered.TrySetResult();
            if (HoldSubscription) await ReleaseSubscription.Task.WaitAsync(cancellationToken);
            var subscription = new BillingSubscription(2, reference, customerId, productHandle, "Gold", 2900, "USD", "active", DateTimeOffset.UtcNow.AddMonths(1));
            _subscriptions[reference] = subscription;
            if (LoseSubscriptionResponse) { LoseSubscriptionResponse = false; throw new BillingProviderException(null, true); }
            return subscription;
        }
        public Task<SubscriptionPage> ListSubscriptionsAsync(int customerId, int page, CancellationToken cancellationToken) =>
            Task.FromResult(new SubscriptionPage(Array.Empty<BillingSubscription>(), false));
    }
}
