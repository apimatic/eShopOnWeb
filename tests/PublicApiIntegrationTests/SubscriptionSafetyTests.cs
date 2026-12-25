using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionSafetyTests
{
    private static readonly ApplicationUser User = new() { Id = "shopper-1", Email = "shopper@example.com" };
    private static BillingContext Context(string database) => new(new DbContextOptionsBuilder<BillingContext>().UseInMemoryDatabase(database).Options);
    private static SubscriptionService Service(BillingContext db, FakeMaxio remote) => new(db,
        new MaxioClient(new HttpClient(remote, false), Options.Create(new MaxioSettings { ApiKey = "test-key", BaseUrl = "http://localhost:1234", ProductFamilyHandle = "family" })));

    [TestMethod]
    public void BillingMigrationIsDiscoverableAndGeneratesSql()
    {
        using var db = new BillingContext(new DbContextOptionsBuilder<BillingContext>().UseSqlServer("Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [CustomerAttempts]");
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionAttempts]");
    }

    [TestMethod]
    public async Task ConcurrentFirstSignupsCreateOnlyOneCustomer()
    {
        var database = Guid.NewGuid().ToString();
        using var db1 = Context(database);
        using var db2 = Context(database);
        using var remote = new FakeMaxio { BlockCustomer = true };
        var first = Service(db1, remote).Subscribe(User, "plan", CancellationToken.None);
        await remote.CustomerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(db2, remote).Subscribe(User, "plan", CancellationToken.None));
        }
        finally { remote.CustomerRelease.TrySetResult(true); }
        await first;
        Assert.AreEqual(1, remote.CustomerPosts);
        Assert.AreEqual(1, remote.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnlyOneSubscription()
    {
        var database = Guid.NewGuid().ToString();
        using var db1 = Context(database);
        using var db2 = Context(database);
        using var db3 = Context(database);
        using var remote = new FakeMaxio { BlockSubscription = true };
        var first = Service(db1, remote).Subscribe(User, "plan", CancellationToken.None);
        await remote.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(db2, remote).Subscribe(User, "plan", CancellationToken.None));
        }
        finally { remote.Release.TrySetResult(true); }
        var created = await first;
        var retried = await Service(db3, remote).Subscribe(User, "plan", CancellationToken.None);
        Assert.AreEqual(created.Id, retried.Id);
        Assert.AreEqual(1, remote.CustomerPosts);
        Assert.AreEqual(1, remote.SubscriptionPosts);
        Assert.AreEqual("remittance", created.PaymentCollectionMethod);
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledWithoutAnotherPost()
    {
        var database = Guid.NewGuid().ToString();
        using var db1 = Context(database);
        using var db2 = Context(database);
        using var remote = new FakeMaxio { LoseSubscriptionResponse = true };
        await Assert.ThrowsExceptionAsync<MaxioException>(() => Service(db1, remote).Subscribe(User, "plan", CancellationToken.None));
        var recovered = await Service(db2, remote).Subscribe(User, "plan", CancellationToken.None);
        Assert.AreEqual(42L, recovered.Id);
        Assert.AreEqual(1, remote.SubscriptionPosts);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool BlockCustomer;
        public bool BlockSubscription;
        public bool LoseSubscriptionResponse;
        public TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> CustomerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> CustomerRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
        private object Customer() => new { customer = new { id = 7, reference = _customerReference } };
        private object Subscription() => new { subscription = new { id = 42, reference = _subscriptionReference, state = "active", currency = "USD", product_price_in_cents = 2900, balance_in_cents = 2900, payment_collection_method = "remittance", customer = new { id = 7 }, product = new { handle = "plan", name = "Plan", interval = 1, interval_unit = "month" } } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (path.EndsWith("/products.json")) return Json(new[] { new { product = new { handle = "plan", name = "Plan", interval = 1, interval_unit = "month", price_in_cents = 2900 } } });
            if (path == "/customers/lookup.json") return _customerReference == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(Customer());
            if (path == "/subscriptions/lookup.json") return _subscriptionReference == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(Subscription());
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerPosts);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                CustomerEntered.TrySetResult(true);
                if (BlockCustomer) await CustomerRelease.Task.WaitAsync(ct);
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                return Json(Customer());
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionPosts);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var subscription = body.RootElement.GetProperty("subscription");
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                var reference = subscription.GetProperty("reference").GetString();
                Entered.TrySetResult(true);
                if (BlockSubscription) await Release.Task.WaitAsync(ct);
                _subscriptionReference = reference;
                if (LoseSubscriptionResponse) throw new HttpRequestException("Simulated lost response");
                return Json(Subscription());
            }
            throw new InvalidOperationException("Unexpected Maxio request: " + path);
        }
    }
}
