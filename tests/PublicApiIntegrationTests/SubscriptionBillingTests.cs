using System;
using System.Linq;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task ReconcilesBothWritesWhenTheConnectionFailsAfterProviderAcceptsThem()
    {
        var handler = new ProviderStub { FailWritesAfterAcceptance = true };
        var options = DatabaseOptions();
        await using var db = new AppIdentityDbContext(options);
        var service = Service(handler, db);
        var user = User();

        var first = await service.Subscribe(user, "pro", CancellationToken.None);
        var second = await service.Subscribe(user, "pro", CancellationToken.None);

        Assert.AreEqual(23, first.Id);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(x => x.ProviderId != null));
    }

    [TestMethod]
    public async Task ConcurrentSignupUsesOneProviderWriteAndRejectsAnUnofferedPlan()
    {
        var handler = new ProviderStub { DelaySubscription = true };
        var options = DatabaseOptions();
        await using var db1 = new AppIdentityDbContext(options);
        await using var db2 = new AppIdentityDbContext(options);
        var service1 = Service(handler, db1);
        var service2 = Service(handler, db2);
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => service1.Subscribe(User(), "not-offered", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerWrites);

        // Create the customer first so the test races specifically on the subscription claim.
        handler.CustomerReference = ReferenceForCustomer(User().Id);
        var one = Capture(service1.Subscribe(User(), "pro", CancellationToken.None));
        await handler.SubscriptionStarted.Task;
        var two = Capture(service2.Subscribe(User(), "pro", CancellationToken.None));
        var results = await Task.WhenAll(one, two);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual(1, results.Count(x => x is SubscriptionDto));
        Assert.AreEqual(1, results.Count(x => x is BillingPendingException));
    }

    private static async Task<object> Capture(Task<SubscriptionDto> task)
    {
        try { return await task; }
        catch (BillingPendingException ex) { return ex; }
    }

    private static string ReferenceForCustomer(string userId)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("customer\n" + userId + "\n"));
        return "eshop-customer-" + Convert.ToHexString(bytes).ToLowerInvariant();
    }
    private static ApplicationUser User() => new() { Id = "test-user", Email = "test@example.invalid" };
    private static DbContextOptions<AppIdentityDbContext> DatabaseOptions() => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static SubscriptionBillingService Service(ProviderStub handler, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        return new SubscriptionBillingService(new MaxioAdvancedBillingClient(new HttpClient(handler), options), new MaxioSettings { ProductFamilyHandle = "family" }, db);
    }

    private sealed class ProviderStub : HttpMessageHandler
    {
        public bool FailWritesAfterAcceptance { get; init; }
        public bool DelaySubscription { get; init; }
        public string? CustomerReference { get; set; }
        private string? _subscriptionReference;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public TaskCompletionSource<bool> SubscriptionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/")) return Json("[{\"product\":{\"id\":1,\"name\":\"Pro\",\"handle\":\"pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("/customers/lookup.json")) return CustomerReference == null ? Json("{}", HttpStatusCode.NotFound) : Json(CustomerJson());
            if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerWrites);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                CustomerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                if (FailWritesAfterAcceptance) throw new HttpRequestException("Connection lost after acceptance");
                return Json(CustomerJson());
            }
            if (path.EndsWith("/subscriptions/lookup.json")) return _subscriptionReference == null ? Json("{}", HttpStatusCode.NotFound) : Json(SubscriptionJson());
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionWrites);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var reference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                Assert.AreEqual("remittance", body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
                SubscriptionStarted.TrySetResult(true);
                if (DelaySubscription) await Task.Delay(500, token);
                _subscriptionReference = reference;
                if (FailWritesAfterAcceptance) throw new HttpRequestException("Connection lost after acceptance");
                return Json(SubscriptionJson());
            }
            throw new InvalidOperationException("Unexpected stub request: " + path);
        }

        private string CustomerJson() => JsonSerializer.Serialize(new { customer = new { id = 12, reference = CustomerReference } });
        private string SubscriptionJson() => JsonSerializer.Serialize(new { subscription = new { id = 23, reference = _subscriptionReference, state = "active", product_price_in_cents = 29900, product = new { id = 1, handle = "pro", name = "Pro" }, customer = new { id = 12 } } });
        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
