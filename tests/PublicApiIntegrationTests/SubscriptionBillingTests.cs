using System;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    private static ApplicationUser User() => new() { Id = "test-user", UserName = "shopper", Email = "shopper@example.test" };

    [TestMethod]
    public async Task ConfigurationBaseUrlOverridesDerivedServer()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test", ["Maxio:Subdomain"] = "unused",
            ["Maxio:ProductFamilyHandle"] = "family", ["Maxio:BaseUrl"] = "https://proxy.example.test/prefix"
        }).Build();
        var handler = new ProviderStub();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSubscriptionBilling(config);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<MaxioAdvancedBillingClient>();
        await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:family" });
        Assert.AreEqual("proxy.example.test", handler.LastRequestUri!.Host);
        StringAssert.StartsWith(handler.LastRequestUri.AbsolutePath, "/prefix/product_families/");
    }

    [TestMethod]
    public void SqlServerMigrationIncludesPersistentClaims()
    {
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=unused;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [BillingWriteClaims]");
        StringAssert.Contains(script, "[ProviderId] int NULL");
    }
    private static SubscriptionBillingService Service(ProviderStub provider, string database)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 0 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(provider), options);
        var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(database).Options);
        return new SubscriptionBillingService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionBillingService>.Instance);
    }

    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ReconcilesLostWriteResponsesWithoutResending(bool loseCustomer, bool loseSubscription)
    {
        var provider = new ProviderStub { LoseCustomer = loseCustomer, LoseSubscription = loseSubscription };
        var database = Guid.NewGuid().ToString();
        var service = Service(provider, database);
        var first = await service.Subscribe(User(), "pro", CancellationToken.None);
        var again = await service.Subscribe(User(), "pro", CancellationToken.None);
        Assert.AreEqual(42, first.Id);
        Assert.AreEqual(first.Id, again.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
        Assert.IsTrue(provider.SawRemittance);
        await using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(database).Options);
        Assert.AreEqual(2, await db.BillingWriteClaims.CountAsync(c => c.Status == "resolved" && c.ProviderId != null));
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnresolvedWriteRemainsClaimedAndIsNeverResent(bool customer)
    {
        var provider = new ProviderStub { CustomerExists = !customer, LoseCustomer = customer, LoseSubscription = !customer, DropBeforeRecording = true };
        var database = Guid.NewGuid().ToString();
        var service = Service(provider, database);
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(User(), "pro", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(User(), "pro", CancellationToken.None));
        Assert.AreEqual(customer ? 1 : 0, provider.CustomerWrites);
        Assert.AreEqual(customer ? 0 : 1, provider.SubscriptionWrites);
        await using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(database).Options);
        Assert.AreEqual(1, await db.BillingWriteClaims.CountAsync(c => c.Status == "pending"));
    }

    [TestMethod]
    public async Task ConcurrentRequestsClaimBeforeCreatingCustomer()
    {
        var provider = new ProviderStub { PauseCustomer = true };
        var database = Guid.NewGuid().ToString();
        var first = Service(provider, database).Subscribe(User(), "pro", CancellationToken.None);
        await provider.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(provider, database).Subscribe(User(), "pro", CancellationToken.None));
        }
        finally { provider.ContinueCustomer.TrySetResult(true); }
        Assert.AreEqual(42, (await first).Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentRequestsClaimBeforeCreatingSubscription()
    {
        var provider = new ProviderStub { CustomerExists = true, PauseSubscription = true };
        var database = Guid.NewGuid().ToString();
        var first = Service(provider, database).Subscribe(User(), "pro", CancellationToken.None);
        await provider.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(provider, database).Subscribe(User(), "pro", CancellationToken.None));
        }
        finally { provider.ContinueSubscription.TrySetResult(true); }
        Assert.AreEqual(42, (await first).Id);
        Assert.AreEqual(0, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private sealed class ProviderStub : HttpMessageHandler
    {
        public bool LoseCustomer, LoseSubscription, PauseCustomer, PauseSubscription, SawRemittance, DropBeforeRecording;
        public bool CustomerExists { set => _customer = value; }
        public Uri? LastRequestUri { get; private set; }
        public int CustomerWrites, SubscriptionWrites;
        private volatile bool _customer, _subscription;
        public TaskCompletionSource<bool> CustomerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ContinueCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SubscriptionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ContinueSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            LastRequestUri = request.RequestUri;
            if (path.Contains("/product_families/")) return Reply(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"name\":\"Pro\",\"handle\":\"pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") return _customer ? Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":7}}") : Reply(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerWrites);
                CustomerStarted.TrySetResult(true);
                if (PauseCustomer) await ContinueCustomer.Task.WaitAsync(ct);
                if (LoseCustomer && DropBeforeRecording) throw new HttpRequestException("response lost");
                _customer = true;
                if (LoseCustomer) throw new HttpRequestException("response lost");
                return Reply(HttpStatusCode.Created, "{\"customer\":{\"id\":7}}");
            }
            if (path == "/subscriptions/lookup.json") return _subscription ? Reply(HttpStatusCode.OK, "{\"subscription\":{\"id\":42,\"product\":{\"handle\":\"pro\"},\"state\":\"active\"}}") : Reply(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionWrites);
                SawRemittance = (await request.Content!.ReadAsStringAsync(ct)).Contains("\"payment_collection_method\":\"remittance\"");
                SubscriptionStarted.TrySetResult(true);
                if (PauseSubscription) await ContinueSubscription.Task.WaitAsync(ct);
                if (LoseSubscription && DropBeforeRecording) throw new HttpRequestException("response lost");
                _subscription = true;
                if (LoseSubscription) throw new HttpRequestException("response lost");
                return Reply(HttpStatusCode.Created, "{\"subscription\":{\"id\":42,\"product\":{\"handle\":\"pro\"},\"state\":\"active\"}}");
            }
            throw new InvalidOperationException("Unexpected stub operation: " + path);
        }
    }
}
