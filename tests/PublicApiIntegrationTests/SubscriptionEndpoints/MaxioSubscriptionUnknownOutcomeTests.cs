using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class MaxioSubscriptionUnknownOutcomeTests
{
    [TestMethod]
    public async Task LostCustomerCreateRemainsUnknownAndCannotCreateADuplicate()
    {
        var handler = new MaxioStubHandler(failCustomerCreate: true, failSubscriptionCreate: false);
        using var db = CreateDbContext();
        var service = CreateService(handler, db);

        var first = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() =>
            service.SubscribeAsync("customer-loss-user", "customer-loss@example.test", "eshop-pro", CancellationToken.None));

        Assert.AreEqual(503, first.StatusCode);
        Assert.IsTrue(first.OutcomeUnknown);
        Assert.AreEqual("customer_outcome_unknown", first.Code);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual("Unknown", (await db.MaxioCustomerLinks.SingleAsync()).State);

        var retry = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() =>
            service.SubscribeAsync("customer-loss-user", "customer-loss@example.test", "basic-plan", CancellationToken.None));

        Assert.IsTrue(retry.OutcomeUnknown);
        Assert.AreEqual(1, handler.CustomerCreateCount);
    }

    [TestMethod]
    public async Task LostSubscriptionCreateRemainsUnknownAndCannotCreateADuplicate()
    {
        var handler = new MaxioStubHandler(failCustomerCreate: false, failSubscriptionCreate: true);
        using var db = CreateDbContext();
        var service = CreateService(handler, db);

        var first = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() =>
            service.SubscribeAsync("subscription-loss-user", "subscription-loss@example.test", "eshop-pro", CancellationToken.None));

        Assert.AreEqual(503, first.StatusCode);
        Assert.IsTrue(first.OutcomeUnknown);
        Assert.AreEqual("subscription_outcome_unknown", first.Code);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
        Assert.AreEqual("Unknown", (await db.MaxioSubscriptionClaims.SingleAsync()).State);
        Assert.AreEqual("invoice", ReadCollectionMethod(handler.SubscriptionCreateBody));

        var retry = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() =>
            service.SubscribeAsync("subscription-loss-user", "subscription-loss@example.test", "eshop-pro", CancellationToken.None));

        Assert.IsTrue(retry.OutcomeUnknown);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
    }

    private static AppIdentityDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new AppIdentityDbContext(options);
    }

    private static MaxioSubscriptionBillingService CreateService(MaxioStubHandler handler, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Logging = new LoggingOptions { LogRequestBody = false, LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.Site = "test-site";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = new MaxioBillingSettings { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" };

        return new MaxioSubscriptionBillingService(client, db, settings, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static string? ReadCollectionMethod(string? body)
    {
        if (body is null)
            return null;

        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString();
    }

    private sealed class MaxioStubHandler : HttpMessageHandler
    {
        private readonly bool _failCustomerCreate;
        private readonly bool _failSubscriptionCreate;

        public MaxioStubHandler(bool failCustomerCreate, bool failSubscriptionCreate)
        {
            _failCustomerCreate = failCustomerCreate;
            _failSubscriptionCreate = failSubscriptionCreate;
        }

        public int CustomerCreateCount { get; private set; }

        public int SubscriptionCreateCount { get; private set; }

        public string? SubscriptionCreateBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

            if (method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """
                    [
                      { "product": { "id": 1, "name": "Pro Plan", "handle": "eshop-pro", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "require_credit_card": false } },
                      { "product": { "id": 2, "name": "Basic Plan", "handle": "basic-plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "require_credit_card": false } }
                    ]
                    """);

            if (method == HttpMethod.Get && path.EndsWith("/site.json", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{ "site": { "relationship_invoicing_enabled": false } }""");

            if (method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
                return Json(HttpStatusCode.NotFound, """{ "errors": ["not found"] }""");

            if (method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                CustomerCreateCount++;
                if (_failCustomerCreate)
                    throw new HttpRequestException("connection dropped after customer write");

                return Json(HttpStatusCode.OK, """{ "customer": { "id": 41, "reference": "customer-reference" } }""");
            }

            if (method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
                return Json(HttpStatusCode.NotFound, """{ "errors": ["not found"] }""");

            if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                SubscriptionCreateCount++;
                SubscriptionCreateBody = body;
                if (_failSubscriptionCreate)
                    throw new HttpRequestException("connection dropped after subscription write");

                return Json(HttpStatusCode.OK, """{ "subscription": { "id": 73, "reference": "subscription-reference", "state": "active", "product_price_in_cents": 29900 } }""");
            }

            throw new InvalidOperationException($"Unexpected Maxio request: {method} {request.RequestUri}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new()
        {
            StatusCode = status,
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
