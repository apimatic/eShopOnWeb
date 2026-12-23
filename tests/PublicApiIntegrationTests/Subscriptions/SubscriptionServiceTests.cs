using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public void IdentityMigrationIncludesDurableReservationTable()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=Unused;Integrated Security=true;TrustServerCertificate=true").Options;
        using var db = new AppIdentityDbContext(options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionReservations]");
        StringAssert.Contains(script, "PRIMARY KEY ([Key])");
    }

    [TestMethod]
    public async Task ConcurrentSubmissionsCreateOnlyOneSubscription()
    {
        using var handler = new BillingHandler();
        var gate = new SubscriptionGate();
        var root = new InMemoryDatabaseRoot();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase("concurrent", root).Options;
        await using var db1 = new AppIdentityDbContext(options);
        await using var db2 = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "user-1", Email = "user@example.invalid" };
        var a = new SubscriptionService(Client(handler), db1, gate);
        var b = new SubscriptionService(Client(handler), db2, gate);

        var results = await Task.WhenAll(a.Subscribe(user, "pro", CancellationToken.None), b.Subscribe(user, "pro", CancellationToken.None));
        Assert.AreEqual(1, handler.CreateCount);
        Assert.AreEqual(42L, results[0].Subscription!.Id);
        Assert.AreEqual(42L, results[1].Subscription!.Id);
        Assert.AreEqual("remittance", handler.CollectionMethod);
    }

    [TestMethod]
    public async Task UnknownOutcomeNeverSendsAnotherCreate()
    {
        using var handler = new BillingHandler { FailCreate = true };
        var gate = new SubscriptionGate();
        var root = new InMemoryDatabaseRoot();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase("ambiguous", root).Options;
        await using var db1 = new AppIdentityDbContext(options);
        await using var db2 = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "user-2", Email = "user@example.invalid" };

        var first = await new SubscriptionService(Client(handler), db1, gate).Subscribe(user, "pro", CancellationToken.None);
        var retry = await new SubscriptionService(Client(handler), db2, gate).Subscribe(user, "pro", CancellationToken.None);

        Assert.IsNull(first.Subscription);
        StringAssert.Contains(first.Error!, "pending reconciliation");
        StringAssert.Contains(retry.Error!, "pending reconciliation");
        Assert.AreEqual(1, handler.CreateCount);
    }

    [TestMethod]
    public async Task LostResponseIsRecoveredByReference()
    {
        using var handler = new BillingHandler { LoseSuccessfulResponse = true, RelationshipInvoicing = false };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "user-3", Email = "user@example.invalid" };
        var service = new SubscriptionService(Client(handler), db, new SubscriptionGate());

        var result = await service.Subscribe(user, "pro", CancellationToken.None);

        Assert.AreEqual(42L, result.Subscription!.Id);
        Assert.AreEqual("invoice", handler.CollectionMethod);
        Assert.AreEqual(1, handler.CreateCount);
    }

    private static MaxioClient Client(HttpMessageHandler handler) => new(new HttpClient(handler, false), Options.Create(new MaxioOptions
    {
        ApiKey = "fake-key", BaseUrl = "http://localhost:1234/prefix", ProductFamilyHandle = "family"
    }));

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int CreateCount { get; private set; }
        public bool FailCreate { get; set; }
        public bool LoseSuccessfulResponse { get; set; }
        public bool RelationshipInvoicing { get; set; } = true;
        public string? CollectionMethod { get; private set; }
        private bool _created;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.IsTrue(request.RequestUri!.AbsolutePath.StartsWith("/prefix/", StringComparison.Ordinal));
            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/site.json")) return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":" + (RelationshipInvoicing ? "true" : "false") + "}}");
            if (path.EndsWith("/products.json")) return Json("[{\"product\":{\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
            if (path.EndsWith("/customers/lookup.json")) return Json("{\"customer\":{\"id\":7}}");
            if (path.EndsWith("/subscriptions/lookup.json")) return _created ? Json(SubscriptionJson) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                CreateCount++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.IsTrue(body.RootElement.TryGetProperty("uniqueness_token", out _));
                CollectionMethod = body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString();
                await Task.Delay(30, cancellationToken);
                if (FailCreate) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                _created = true;
                if (LoseSuccessfulResponse) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                return Json(SubscriptionJson);
            }
            Assert.Fail($"Unexpected Maxio path: {path}");
            throw new InvalidOperationException();
        }
        private const string SubscriptionJson = "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":29900,\"currency\":\"USD\",\"customer\":{\"id\":7},\"product\":{\"handle\":\"pro\",\"name\":\"Pro\"}}}";
        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
