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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public void ClaimMigrationGeneratesSqlWithoutConnectingToAServer()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=example.invalid;Database=Unused;Integrated Security=true;TrustServerCertificate=true")
            .Options;
        using var db = new CatalogContext(options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [BillingClaims]");
        StringAssert.Contains(script, "[ProviderId] int NULL");
    }

    [TestMethod]
    public void ProductionRequiresAPrivateJwtSigningKey()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.ThrowsException<InvalidOperationException>(() => JwtSigningKey.Get(empty, false));
        Assert.IsTrue(JwtSigningKey.Get(empty, true).Length >= 32);
        var configured = new ConfigurationBuilder().AddInMemoryCollection(new[] {
            new System.Collections.Generic.KeyValuePair<string, string?>("Authentication:JwtSigningKey", new string('q', 40))
        }).Build();
        Assert.AreEqual(40, JwtSigningKey.Get(configured, false).Length);
    }

    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutRepeatingEitherWrite()
    {
        var handler = new BillingHandler { CommitCustomer = true, CommitSubscription = true };
        await using var db = Database();
        var service = Service(handler, db);
        var user = new ApplicationUser { Id = "user-1", Email = "buyer@example.test" };
        var result = await service.Subscribe(user, "basic-plan", CancellationToken.None);
        var repeat = await service.Subscribe(user, "basic-plan", CancellationToken.None);

        Assert.AreEqual(73, result.Id);
        Assert.AreEqual(result.Id, repeat.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(x => x.ProviderId != null));
        StringAssert.Contains(handler.SubscriptionBody!, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task UnresolvedCustomerWriteRemainsClaimedAndIsNotRepeated()
    {
        var handler = new BillingHandler();
        await using var db = Database();
        var service = Service(handler, db);
        var user = new ApplicationUser { Id = "user-2", Email = "buyer@example.test" };
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "basic-plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "basic-plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(x => x.ProviderId == null));
    }

    [TestMethod]
    public async Task UnresolvedSubscriptionWriteRemainsClaimedAndIsNotRepeated()
    {
        var handler = new BillingHandler { CommitCustomer = true };
        await using var db = Database();
        var service = Service(handler, db);
        var user = new ApplicationUser { Id = "user-3", Email = "buyer@example.test" };
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "basic-plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "basic-plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(x => x.ProviderId == null));
    }

    private static CatalogContext Database() => new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static SubscriptionService Service(BillingHandler handler, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>("Maxio:ProductFamilyHandle", "family") }).Build();
        return new SubscriptionService(new MaxioAdvancedBillingClient(http, options), db, config);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool CommitCustomer { get; init; }
        public bool CommitSubscription { get; init; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public string? SubscriptionBody { get; private set; }
        private bool _customer;
        private bool _subscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json("[{\"product\":{\"id\":1,\"name\":\"Basic\",\"handle\":\"basic-plan\",\"price_in_cents\":2900}}]");
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json") return _customer ? Json("{\"customer\":{\"id\":37}}") : Missing();
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                _customer = CommitCustomer;
                throw new HttpRequestException("connection lost after customer write");
            }
            if (path == "/subscriptions/lookup.json") return _subscription ? Json("{\"subscription\":{\"id\":73,\"customer\":{\"id\":37},\"product\":{\"handle\":\"basic-plan\"},\"state\":\"active\"}}") : Missing();
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                SubscriptionBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                _subscription = CommitSubscription;
                throw new HttpRequestException("connection lost after subscription write");
            }
            throw new InvalidOperationException("Unexpected provider request: " + path);
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };
    }
}
