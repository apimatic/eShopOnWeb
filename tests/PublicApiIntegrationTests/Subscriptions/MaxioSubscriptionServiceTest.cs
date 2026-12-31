using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public sealed class MaxioSubscriptionServiceTest
{
    [TestMethod]
    public async Task Subscribe_ReconcilesAcceptedWritesAndRepeatedRequestsDoNotDuplicate()
    {
        var handler = new AcceptedWritesWithDroppedResponsesHandler();
        using var httpClient = new HttpClient(handler);
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(2),
            Retry = new RetryOptions { MaxRetries = 0 }
        };
        options.Server.Production.Us.BaseUrl = "https://stub.maxio.test";
        var maxioClient = new MaxioAdvancedBillingClient(httpClient, options);

        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase($"MaxioSubscriptionTest-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppIdentityDbContext(dbOptions);
        var user = new ApplicationUser
        {
            Id = "integration-user-id",
            UserName = "shopper@example.test",
            Email = "shopper@example.test"
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var service = new MaxioSubscriptionService(
            maxioClient,
            db,
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-key",
                Subdomain = "stub",
                ProductFamilyHandle = "unit-test-family"
            }),
            NullLogger<MaxioSubscriptionService>.Instance);

        var first = await service.SubscribeAsync(user, "eshop-pro", "test-trace-1", CancellationToken.None);
        var second = await service.SubscribeAsync(user, "eshop-pro", "test-trace-2", CancellationToken.None);
        var mySubscriptions = await service.GetMySubscriptionsAsync(user, "test-trace-3", CancellationToken.None);

        Assert.AreEqual("completed", first.Status);
        Assert.AreEqual(987, first.Subscription?.SubscriptionId);
        Assert.AreEqual("eshop-pro", first.Subscription?.PlanHandle);
        Assert.AreEqual(299m, first.Subscription?.Price);
        Assert.AreEqual("active", first.Subscription?.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), first.Subscription?.NextBillingDate);
        Assert.AreEqual("completed", second.Status);
        Assert.AreEqual(1, mySubscriptions.Subscriptions.Count);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
        StringAssert.Contains(handler.SubscriptionCreateBody!, "\"payment_collection_method\":\"invoice\"");
        Assert.IsTrue((await db.MaxioCustomerLinks.SingleAsync()).IsComplete);
        Assert.IsTrue((await db.MaxioSubscriptionClaims.SingleAsync()).IsComplete);
    }

    private sealed class AcceptedWritesWithDroppedResponsesHandler : HttpMessageHandler
    {
        private bool _customerCreated;
        private bool _subscriptionCreated;

        public int CustomerCreateCount { get; private set; }
        public int SubscriptionCreateCount { get; private set; }
        public string? SubscriptionCreateBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (path.EndsWith("/product_families/handle:unit-test-family/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    "[{\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return _customerCreated
                    ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":345,\"reference\":\"customer-reference\"}}")
                    : Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                CustomerCreateCount++;
                _ = await request.Content!.ReadAsStringAsync(cancellationToken);
                _customerCreated = true;
                throw new HttpRequestException("Simulated connection loss after Maxio accepted the customer.");
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return _subscriptionCreated
                    ? Json(HttpStatusCode.OK, SubscriptionJson)
                    : Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                SubscriptionCreateCount++;
                SubscriptionCreateBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                _subscriptionCreated = true;
                throw new HttpRequestException("Simulated connection loss after Maxio accepted the subscription.");
            }

            if (path.EndsWith("/customers/345/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
            }

            return Json(HttpStatusCode.NotFound, string.Empty);
        }

        private const string SubscriptionJson = "{\"subscription\":{\"id\":987,\"state\":\"active\",\"product_price_in_cents\":29900,\"currency\":\"USD\",\"current_period_ends_at\":\"2027-01-31T00:00:00Z\",\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\",\"price_in_cents\":29900}}}";

        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
