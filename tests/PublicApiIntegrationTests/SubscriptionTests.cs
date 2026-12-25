using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionTests
{
    private static readonly ApplicationUser User = new() { Id = "user-1", Email = "shopper@example.test" };
    private static DbContextOptions<AppIdentityDbContext> Database() => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static SubscriptionService Service(FakeMaxio handler, AppIdentityDbContext db) => new(
        new MaxioClient(new HttpClient(handler, false), Options.Create(new MaxioOptions { ApiKey = "test", BaseUrl = "https://billing.example.test", ProductFamilyHandle = "family" })), db);

    [TestMethod]
    public void ProductionRejectsMissingOrKnownDemoSigningKey()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.ThrowsException<InvalidOperationException>(() => new JwtSigningKey(empty, false));
        var known = new ConfigurationBuilder().AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { ["Jwt:SigningKey"] = Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY }).Build();
        Assert.ThrowsException<InvalidOperationException>(() => new JwtSigningKey(known, false));
    }

    [TestMethod]
    public async Task ParallelEnrollmentsCreateOnlyOneSubscription()
    {
        var handler = new FakeMaxio(); var options = Database();
        await using var db1 = new AppIdentityDbContext(options); await using var db2 = new AppIdentityDbContext(options);
        var results = await Task.WhenAll(Service(handler, db1).Subscribe(User, "pro", default), Service(handler, db2).Subscribe(User, "pro", default));
        Assert.AreEqual(1, handler.Creates);
        Assert.AreEqual(results[0].Id, results[1].Id);
        Assert.AreEqual("remittance", handler.CollectionMethod);
    }

    [TestMethod]
    public async Task LostCreateResponseIsRecoveredByReference()
    {
        var handler = new FakeMaxio { LoseResponse = true }; var options = Database();
        await using var db1 = new AppIdentityDbContext(options); await using var db2 = new AppIdentityDbContext(options);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => Service(handler, db1).Subscribe(User, "pro", default));
        var recovered = await Service(handler, db2).Subscribe(User, "pro", default);
        Assert.AreEqual(999L, recovered.Id);
        Assert.AreEqual(1, handler.Creates);
    }

    [TestMethod]
    public async Task UnknownOutcomeDoesNotIssueASecondCreate()
    {
        var handler = new FakeMaxio { LoseResponse = true, DoNotCreate = true }; var options = Database();
        await using var db1 = new AppIdentityDbContext(options); await using var db2 = new AppIdentityDbContext(options);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => Service(handler, db1).Subscribe(User, "pro", default));
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => Service(handler, db2).Subscribe(User, "pro", default));
        Assert.AreEqual(1, handler.Creates);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public bool LoseResponse { get; set; }
        public bool DoNotCreate { get; set; }
        public int Creates;
        public string? CollectionMethod;
        private string? _subscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json")) return Reply("[{\"product\":{\"id\":10,\"name\":\"Pro\",\"handle\":\"pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
            if (path == "/site.json") return Reply("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json") return Reply("{\"customer\":{\"id\":123}}");
            if (path == "/subscriptions/lookup.json") return _subscription == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Reply(_subscription);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Creates);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var sub = body.RootElement.GetProperty("subscription");
                CollectionMethod = sub.GetProperty("payment_collection_method").GetString();
                var reference = sub.GetProperty("reference").GetString();
                if (!DoNotCreate) _subscription = JsonSerializer.Serialize(new { subscription = new { id = 999, reference, state = "active", product_price_in_cents = 29900, customer = new { id = 123 }, product = new { handle = "pro", interval = 1, interval_unit = "month" } } });
                await Task.Delay(50, ct);
                if (LoseResponse) throw new HttpRequestException("Response lost");
                return Reply(_subscription!);
            }
            throw new InvalidOperationException("Unexpected Maxio request: " + path);
        }

        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
