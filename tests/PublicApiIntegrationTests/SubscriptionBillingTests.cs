using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task AllSubscriptionEndpointsRequireBearerAuthentication()
    {
        using var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "pro" })).StatusCode);
    }

    [TestMethod]
    public async Task UnofferedPlanDoesNotCreateCustomerOrSubscription()
    {
        var provider = new FakeProvider();
        await using var db = new CatalogContext(Database());
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => Service(provider, db).Subscribe(User(), "other", CancellationToken.None));
        Assert.AreEqual(0, provider.CustomerWrites);
        Assert.AreEqual(0, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutResendingEitherWrite()
    {
        var provider = new FakeProvider { LoseCustomerResponse = true, LoseSubscriptionResponse = true };
        var options = Database();
        await using var db = new CatalogContext(options);
        var service = Service(provider, db);
        var result = await service.Subscribe(User(), "pro", CancellationToken.None);
        Assert.AreEqual(7, result.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(x => x.ResolvedAt != null));
        var again = await service.Subscribe(User(), "pro", CancellationToken.None);
        Assert.AreEqual(result.Id, again.Id);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentIsStoppedBeforeSecondProviderWrite()
    {
        var provider = new FakeProvider { BlockSubscription = true };
        var options = Database();
        await using var db1 = new CatalogContext(options);
        await using var db2 = new CatalogContext(options);
        var first = Service(provider, db1).Subscribe(User(), "pro", CancellationToken.None);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(provider, db2).Subscribe(User(), "pro", CancellationToken.None));
        provider.Continue.TrySetResult(true);
        var result = await first;
        Assert.AreEqual(7, result.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentCustomerCreationIsClaimedBeforeSending()
    {
        var provider = new FakeProvider { BlockCustomer = true };
        var options = Database();
        await using var db1 = new CatalogContext(options);
        await using var db2 = new CatalogContext(options);
        var first = Service(provider, db1).Subscribe(User(), "pro", CancellationToken.None);
        await provider.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(provider, db2).Subscribe(User(), "pro", CancellationToken.None));
        provider.ContinueCustomer.TrySetResult(true);
        await first;
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task BackgroundReconciliationSettlesAnInitiallyUnknownSubscription()
    {
        var provider = new FakeProvider { LoseSubscriptionResponse = true, HideSubscription = true };
        await using var db = new CatalogContext(Database());
        var service = Service(provider, db);
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(User(), "pro", CancellationToken.None));
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(x => x.ResolvedAt == null));
        provider.HideSubscription = false;
        await service.ReconcilePending(CancellationToken.None);
        Assert.AreEqual(0, await db.BillingClaims.CountAsync(x => x.ResolvedAt == null));
        Assert.AreEqual(7, (await service.Subscribe(User(), "pro", CancellationToken.None)).Id);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static ApplicationUser User() => new() { Id = "test-user", UserName = "user@example.invalid", Email = "user@example.invalid" };
    private static DbContextOptions<CatalogContext> Database() => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static SubscriptionBilling Service(FakeProvider provider, CatalogContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "http://localhost";
        var client = new MaxioAdvancedBillingClient(new HttpClient(provider, disposeHandler: false), options);
        return new SubscriptionBilling(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionBilling>.Instance);
    }

    private sealed class FakeProvider : HttpMessageHandler
    {
        public bool LoseCustomerResponse, LoseSubscriptionResponse, BlockSubscription, BlockCustomer, HideSubscription;
        public int CustomerWrites, SubscriptionWrites;
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> CustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> ContinueCustomer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _customerReference, _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true,\"test\":true}}");
            if (path.Contains("/product_families/")) return Json("[{\"product\":{\"id\":1,\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900}}]");
            if (path == "/customers/lookup.json") return _customerReference == null ? Missing() : Customer();
            if (path == "/subscriptions/lookup.json") return _subscriptionReference == null || HideSubscription ? Missing() : Subscription();
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerWrites);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                CustomerStarted.TrySetResult(true);
                if (BlockCustomer) await ContinueCustomer.Task.WaitAsync(ct);
                _customerReference = reference;
                if (LoseCustomerResponse) throw new HttpRequestException("connection lost");
                return Customer();
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionWrites);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var reference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                Started.TrySetResult(true);
                if (BlockSubscription) await Continue.Task.WaitAsync(ct);
                _subscriptionReference = reference;
                if (LoseSubscriptionResponse) throw new HttpRequestException("connection lost");
                return Subscription();
            }
            throw new InvalidOperationException("Unexpected SDK request: " + path);
        }

        private HttpResponseMessage Customer() => Json(JsonSerializer.Serialize(new { customer = new { id = 5, reference = _customerReference } }));
        private HttpResponseMessage Subscription() => Json(JsonSerializer.Serialize(new { subscription = new { id = 7, reference = _subscriptionReference, state = "active", product_price_in_cents = 29900, customer = new { id = 5 }, product = new { handle = "pro", name = "Pro" } } }));
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };
    }
}
