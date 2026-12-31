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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public async Task MissingReconciliationResultDoesNotRepeatAnUncertainWrite()
    {
        var handler = new BillingHandler(true, false) { HideCustomer = true };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        var user = new ApplicationUser { Id = "user-1", Email = "test@example.invalid" };
        for (var i = 0; i < 2; i++)
        {
            await using var db = new AppIdentityDbContext(dbOptions);
            var service = new SubscriptionBillingService(client, settings, db);
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "example-plan", CancellationToken.None));
        }
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task LostWriteResponseIsReconciledWithoutSendingAgain(bool loseCustomerResponse, bool loseSubscriptionResponse)
    {
        var handler = new BillingHandler(loseCustomerResponse, loseSubscriptionResponse);
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var settings = new MaxioSettings { ProductFamilyHandle = "family" };
        var user = new ApplicationUser { Id = "user-1", Email = "test@example.invalid" };

        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var service = new SubscriptionBillingService(client, settings, db);
            var result = await service.Subscribe(user, "example-plan", CancellationToken.None);
            Assert.AreEqual(42, result.Id);
            Assert.AreEqual(7, (await db.BillingClaims.FindAsync("customer:user-1"))!.ProviderId);
            Assert.AreEqual(42, (await db.BillingClaims.FindAsync("subscription:user-1:example-plan"))!.ProviderId);
        }
        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var service = new SubscriptionBillingService(client, settings, db);
            var result = await service.Subscribe(user, "example-plan", CancellationToken.None);
            Assert.AreEqual(42, result.Id);
        }
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private sealed class BillingHandler(bool loseCustomer, bool loseSubscription) : HttpMessageHandler
    {
        private bool _customerExists;
        private bool _subscriptionExists;
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public bool HideCustomer { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"name\":\"Example\",\"handle\":\"example-plan\",\"price_in_cents\":29900}}]");
            if (path == "/customers/lookup.json") return _customerExists && !HideCustomer ? Customer() : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions/lookup.json") return _subscriptionExists ? Subscription() : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                _customerExists = true;
                if (loseCustomer) throw new HttpRequestException("Connection lost after customer creation");
                return Customer();
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                _subscriptionExists = true;
                if (loseSubscription) throw new HttpRequestException("Connection lost after subscription creation");
                return Subscription();
            }
            throw new InvalidOperationException("Unexpected provider request: " + path);
        }

        private static Task<HttpResponseMessage> Customer() => Json(HttpStatusCode.OK, "{\"customer\":{\"id\":7}} ");
        private static Task<HttpResponseMessage> Subscription() => Json(HttpStatusCode.OK, "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product\":{\"handle\":\"example-plan\"}}}");
        private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body) => Task.FromResult(new HttpResponseMessage(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
