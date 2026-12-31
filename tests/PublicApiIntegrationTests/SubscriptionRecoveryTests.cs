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
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public async Task LostCustomerResponseIsReconciledBeforeSubscriptionIsCreated()
    {
        var handler = new BillingHandler { LoseCustomerResponse = true };
        await using var db = Database();
        var service = Service(handler, db);
        var result = await service.SubscribeAsync(User(), "plan", CancellationToken.None);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.IsTrue(db.BillingWriteClaims.All(x => x.Completed));
    }

    [TestMethod]
    public async Task LostSubscriptionResponseIsReconciledAndRepeatDoesNotWriteAgain()
    {
        var handler = new BillingHandler { CustomerExists = true, LoseSubscriptionResponse = true };
        await using var db = Database();
        var service = Service(handler, db);
        var first = await service.SubscribeAsync(User(), "plan", CancellationToken.None);
        var second = await service.SubscribeAsync(User(), "plan", CancellationToken.None);
        Assert.AreEqual(42, first.Id);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.IsTrue(db.BillingWriteClaims.Single().Completed);
    }

    [TestMethod]
    public async Task UnknownSubscriptionOutcomeRemainsClaimedAndIsNotResent()
    {
        var handler = new BillingHandler { CustomerExists = true, LoseSubscriptionResponse = true, HideSubscription = true };
        await using var db = Database();
        var service = Service(handler, db);
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.SubscribeAsync(User(), "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.SubscribeAsync(User(), "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.IsFalse(db.BillingWriteClaims.Single().Completed);
    }

    private static AppIdentityDbContext Database() => new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private static ApplicationUser User() => new() { Id = "user-1", UserName = "demo@example.test", Email = "demo@example.test" };
    private static SubscriptionService Service(BillingHandler handler, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
            Retry = new RetryOptions { MaxRetries = 0 }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        return new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool CustomerExists;
        public bool LoseCustomerResponse;
        public bool LoseSubscriptionResponse;
        public bool HideSubscription;
        public int CustomerWrites;
        public int SubscriptionWrites;
        private bool _subscriptionExists;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/")) return Reply(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":100}}]");
            if (path == "/customers/lookup.json") return CustomerExists ? Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":17}}") : Reply(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++; CustomerExists = true;
                if (LoseCustomerResponse) throw new HttpRequestException("connection lost after customer write");
                return Reply(HttpStatusCode.Created, "{\"customer\":{\"id\":17}}");
            }
            if (path == "/subscriptions/lookup.json") return _subscriptionExists && !HideSubscription ? Reply(HttpStatusCode.OK, SubscriptionJson) : Reply(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                var json = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
                using var body = JsonDocument.Parse(json);
                Assert.AreEqual("remittance", body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
                _subscriptionExists = true;
                if (LoseSubscriptionResponse) throw new HttpRequestException("connection lost after subscription write");
                return Reply(HttpStatusCode.Created, SubscriptionJson);
            }
            throw new InvalidOperationException("Unexpected SDK request path: " + path);
        }

        private const string SubscriptionJson = "{\"subscription\":{\"id\":42,\"state\":\"active\",\"customer\":{\"id\":17},\"product\":{\"id\":1,\"handle\":\"plan\"},\"product_price_in_cents\":100}}";
        private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string json) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
