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
    public async Task LostResponsesAreReconciledWithoutRepeatingWrites()
    {
        var handler = new BillingStub();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 0 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db);
        var user = new ApplicationUser { Id = "user-1", UserName = "user@example.test", Email = "user@example.test" };

        var result = await service.Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(123, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
        var repeated = await service.Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(result.Id, repeated.Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DelayedCustomerVisibilityKeepsClaimAndReconcilesOnNextRequest()
    {
        var handler = new BillingStub { HideCustomer = true };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 0 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db);
        var user = new ApplicationUser { Id = "user-1", UserName = "user@example.test", Email = "user@example.test" };
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerPosts);
        await Assert.ThrowsExceptionAsync<BillingConflictException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerPosts);
        handler.HideCustomer = false;
        Assert.AreEqual(123, (await service.Subscribe(user, "plan", CancellationToken.None)).Id);
        Assert.AreEqual(1, handler.CustomerPosts);
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public bool HideCustomer { get; set; }
        public int CustomerPosts { get; private set; }
        public int SubscriptionPosts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("product_families"))
                return Respond(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900}}]");
            if (request.Method == HttpMethod.Get && path.Contains("customers/lookup"))
                return CustomerPosts == 0 || HideCustomer ? Respond(HttpStatusCode.NotFound, "{}") : Respond(HttpStatusCode.OK, "{\"customer\":{\"id\":1,\"reference\":\"eshop-customer-user-1\"}}");
            if (request.Method == HttpMethod.Post && path.EndsWith("customers.json"))
            {
                CustomerPosts++;
                throw new HttpRequestException("connection lost after customer creation");
            }
            if (request.Method == HttpMethod.Get && path.Contains("subscriptions/lookup"))
                return SubscriptionPosts == 0 ? Respond(HttpStatusCode.NotFound, "{}") : Respond(HttpStatusCode.OK, "{\"subscription\":{\"id\":123,\"state\":\"active\",\"customer\":{\"id\":1},\"reference\":\"eshop-subscription-user-1-plan\",\"product\":{\"handle\":\"plan\",\"name\":\"Plan\"}}}");
            if (request.Method == HttpMethod.Post && path.EndsWith("subscriptions.json"))
            {
                SubscriptionPosts++;
                throw new HttpRequestException("connection lost after subscription creation");
            }
            throw new InvalidOperationException("Unexpected SDK call: " + path);
        }
        private static Task<HttpResponseMessage> Respond(HttpStatusCode status, string json) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
