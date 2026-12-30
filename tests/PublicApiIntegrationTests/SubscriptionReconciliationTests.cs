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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionReconciliationTests
{
    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task LostCreateResponseIsReconciledWithoutSendingAnotherWrite(bool loseCustomer, bool loseSubscription)
    {
        var handler = new BillingHandler { LoseCustomer = loseCustomer, LoseSubscription = loseSubscription };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionService>.Instance);
        var user = new ApplicationUser { Id = "user-1", UserName = "shopper", Email = "shopper@example.test" };

        var first = await service.Subscribe(user, "plan", CancellationToken.None);
        var second = await service.Subscribe(user, "plan", CancellationToken.None);

        Assert.AreEqual(42, first.Id);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnknownSubscriptionIsNotSubmittedAgain()
    {
        var handler = new BillingHandler { LoseSubscription = true, HideSubscription = true };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionService>.Instance);
        var user = new ApplicationUser { Id = "user-2", UserName = "shopper", Email = "shopper@example.test" };

        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseCustomer, LoseSubscription, HasCustomer, HasSubscription, HideSubscription;
        public int CustomerWrites, SubscriptionWrites;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900}}]");
            if (path == "/customers/lookup.json") return HasCustomer ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":10}}") : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++; HasCustomer = true;
                if (LoseCustomer) throw new HttpRequestException("connection lost after accepting customer");
                return Json(HttpStatusCode.OK, "{\"customer\":{\"id\":10}}");
            }
            if (path == "/subscriptions/lookup.json") return HasSubscription && !HideSubscription ? Subscription() : Json(HttpStatusCode.NotFound, "");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++; HasSubscription = true;
                if (LoseSubscription) throw new HttpRequestException("connection lost after accepting subscription");
                return Subscription();
            }
            throw new InvalidOperationException("Unexpected test request: " + path);
        }

        private static Task<HttpResponseMessage> Subscription() => Json(HttpStatusCode.OK, "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product\":{\"handle\":\"plan\"}}}");
        private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body) => Task.FromResult(new HttpResponseMessage(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
