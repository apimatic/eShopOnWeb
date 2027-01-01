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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    private static readonly ApplicationUser User = new() { Id = "user-1", Email = "user@example.test" };

    [TestMethod]
    public void IdentityMigrationGeneratesEnrollmentTableForSqlServer()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseSqlServer("Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options;
        using var db = new AppIdentityDbContext(options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionEnrollments]");
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentsCreateOnlyOneSubscription()
    {
        var handler = new BillingHandler();
        var settings = Settings();
        var dbOptions = Database();
        var gate = new SubscriptionConcurrency();
        await using var db1 = new AppIdentityDbContext(dbOptions);
        await using var db2 = new AppIdentityDbContext(dbOptions);
        var one = Service(handler, settings, db1, gate);
        var two = Service(handler, settings, db2, gate);
        var results = await Task.WhenAll(one.Subscribe(User, "plan", default), two.Subscribe(User, "plan", default));
        Assert.AreEqual(results[0].Id, results[1].Id);
        Assert.AreEqual(1, handler.Creates);
        Assert.AreEqual("remittance", handler.CollectionMethod);
    }

    [TestMethod]
    public async Task AcceptedRequestWithLostResponseIsReconciledWithoutAnotherCreate()
    {
        var handler = new BillingHandler { LoseCreateResponse = true };
        var settings = Settings();
        var dbOptions = Database();
        var gate = new SubscriptionConcurrency();
        await using (var db = new AppIdentityDbContext(dbOptions))
            await Assert.ThrowsExceptionAsync<MaxioUnavailableException>(() => Service(handler, settings, db, gate).Subscribe(User, "plan", default));
        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var result = await Service(handler, settings, db, gate).Subscribe(User, "plan", default);
            Assert.AreEqual(123L, result.Id);
        }
        Assert.AreEqual(1, handler.Creates);
    }

    [TestMethod]
    public async Task UnknownOutcomeDoesNotCauseASecondCreate()
    {
        var handler = new BillingHandler { LoseCreateResponse = true, HideSubscription = true };
        var settings = Settings();
        var dbOptions = Database();
        var gate = new SubscriptionConcurrency();
        await using var db = new AppIdentityDbContext(dbOptions);
        var service = Service(handler, settings, db, gate);
        await Assert.ThrowsExceptionAsync<MaxioUnavailableException>(() => service.Subscribe(User, "plan", default));
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => service.Subscribe(User, "plan", default));
        Assert.AreEqual(1, handler.Creates);
    }

    [TestMethod]
    public async Task RejectsProductsOutsideTheConfiguredFamily()
    {
        var handler = new BillingHandler();
        await using var db = new AppIdentityDbContext(Database());
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => Service(handler, Settings(), db, new()).Subscribe(User, "other", default));
        Assert.AreEqual(0, handler.Creates);
    }

    private static DbContextOptions<AppIdentityDbContext> Database() => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static IOptions<MaxioOptions> Settings() => Options.Create(new MaxioOptions { ApiKey = "test", BaseUrl = "https://example.test/prefix", ProductFamilyHandle = "family" });
    private static SubscriptionService Service(BillingHandler handler, IOptions<MaxioOptions> settings, AppIdentityDbContext db, SubscriptionConcurrency gate) => new(new MaxioClient(new HttpClient(handler, false), settings, NullLogger<MaxioClient>.Instance), db, gate, settings);

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Creates { get; private set; }
        public bool LoseCreateResponse { get; init; }
        public bool HideSubscription { get; init; }
        public string? CollectionMethod { get; private set; }
        private bool _created;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("/prefix", request.RequestUri!.AbsolutePath[..7]);
            var path = request.RequestUri.AbsolutePath[7..];
            if (path.Contains("product_families/")) return Reply("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/site.json") return Reply("{\"site\":{\"currency\":\"USD\"}}");
            if (path == "/customers/lookup.json") return Reply("{\"customer\":{\"id\":42,\"reference\":\"eshop-user-1\"}}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                CollectionMethod = json.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString();
                Assert.IsFalse(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("uniqueness_token").GetString()));
                Creates++;
                _created = true;
                if (LoseCreateResponse) throw new HttpRequestException("Response lost");
                return Reply(Subscription());
            }
            if (path == "/subscriptions/lookup.json") return _created && !HideSubscription ? Reply(Subscription()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/subscriptions/123.json") return Reply(Subscription());
            throw new InvalidOperationException("Unexpected billing request");
        }
        private static string Subscription() => "{\"subscription\":{\"id\":123,\"state\":\"active\",\"product_price_in_cents\":2900,\"payment_collection_method\":\"remittance\",\"product\":{\"handle\":\"plan\",\"name\":\"Plan\"},\"customer\":{\"id\":42,\"reference\":\"eshop-user-1\"}}}";
        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
