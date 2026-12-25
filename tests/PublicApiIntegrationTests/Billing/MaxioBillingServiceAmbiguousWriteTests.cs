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
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public sealed class MaxioBillingServiceAmbiguousWriteTests
{
    [TestMethod]
    public async Task UnresolvedCustomerCreateDoesNotCreateAgainOnRetry()
    {
        var database = CreateDatabaseOptions();
        var handler = new BillingStubHandler(failCustomerCreate: true, failSubscriptionCreate: false);
        var maxioClient = CreateClient(handler);
        var user = CreateUser();

        using (var firstContext = new AppIdentityDbContext(database))
        {
            var firstResult = await CreateService(maxioClient, firstContext)
                .SubscribeAsync(user, "test-plan", CancellationToken.None);

            Assert.IsTrue(firstResult.IsPending);
            Assert.AreEqual("pending_confirmation", firstResult.Subscription.State);
        }

        using (var retryContext = new AppIdentityDbContext(database))
        {
            var retryResult = await CreateService(maxioClient, retryContext)
                .SubscribeAsync(user, "test-plan", CancellationToken.None);

            Assert.IsTrue(retryResult.IsPending);
        }

        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path == "/customers.json"));
        Assert.AreEqual(0, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path == "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnresolvedSubscriptionCreateDoesNotCreateAgainOnRetry()
    {
        var database = CreateDatabaseOptions();
        var handler = new BillingStubHandler(failCustomerCreate: false, failSubscriptionCreate: true);
        var maxioClient = CreateClient(handler);
        var user = CreateUser();

        using (var firstContext = new AppIdentityDbContext(database))
        {
            var firstResult = await CreateService(maxioClient, firstContext)
                .SubscribeAsync(user, "test-plan", CancellationToken.None);

            Assert.IsTrue(firstResult.IsPending);
        }

        using (var retryContext = new AppIdentityDbContext(database))
        {
            var retryResult = await CreateService(maxioClient, retryContext)
                .SubscribeAsync(user, "test-plan", CancellationToken.None);

            Assert.IsTrue(retryResult.IsPending);
        }

        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path == "/customers.json"));
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path == "/subscriptions.json"));
        var subscriptionRequest = handler.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Path == "/subscriptions.json");
        StringAssert.Contains(subscriptionRequest.Body!, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task RelationshipInvoicingUsesRemittanceForEnrollmentWithoutACard()
    {
        var database = CreateDatabaseOptions();
        var handler = new BillingStubHandler(
            failCustomerCreate: false,
            failSubscriptionCreate: false,
            relationshipInvoicingEnabled: true);
        var maxioClient = CreateClient(handler);
        var user = CreateUser();

        using var context = new AppIdentityDbContext(database);
        var result = await CreateService(maxioClient, context)
            .SubscribeAsync(user, "test-plan", CancellationToken.None);

        Assert.IsFalse(result.IsPending);
        var subscriptionRequest = handler.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Path == "/subscriptions.json");
        StringAssert.Contains(subscriptionRequest.Body!, "\"payment_collection_method\":\"remittance\"");
    }

    private static DbContextOptions<AppIdentityDbContext> CreateDatabaseOptions()
    {
        return new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
    }

    private static MaxioAdvancedBillingClient CreateClient(HttpMessageHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Environment = ServerEnvironment.Us
        };
        options.Server.Production.Us.Site = "test-site";
        return new MaxioAdvancedBillingClient(new HttpClient(handler), options);
    }

    private static MaxioBillingService CreateService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext)
    {
        return new MaxioBillingService(
            client,
            dbContext,
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-api-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<MaxioBillingService>.Instance,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
    }

    private static ApplicationUser CreateUser()
    {
        return new ApplicationUser
        {
            Id = "test-user-1",
            Email = "shopper@example.test",
            UserName = "shopper@example.test"
        };
    }

    private sealed record RecordedRequest(HttpMethod Method, string Path, string Query, string? Body);

    private sealed class BillingStubHandler : HttpMessageHandler
    {
        private readonly bool _failCustomerCreate;
        private readonly bool _failSubscriptionCreate;
        private readonly bool _relationshipInvoicingEnabled;

        public BillingStubHandler(
            bool failCustomerCreate,
            bool failSubscriptionCreate,
            bool relationshipInvoicingEnabled = false)
        {
            _failCustomerCreate = failCustomerCreate;
            _failSubscriptionCreate = failSubscriptionCreate;
            _relationshipInvoicingEnabled = relationshipInvoicingEnabled;
        }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, path, request.RequestUri.Query, body));

            HttpResponseMessage response;
            if (path == "/site.json")
            {
                var siteJson = _relationshipInvoicingEnabled
                    ? """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}"""
                    : """{"site":{"currency":"USD","relationship_invoicing_enabled":false}}""";
                response = Json(HttpStatusCode.OK, siteJson);
            }
            else if (path.Contains("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                response = Json(HttpStatusCode.OK,
                    """[{"product":{"handle":"test-plan","name":"Test Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""");
            }
            else if (path == "/customers/lookup.json")
            {
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            else if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                if (_failCustomerCreate)
                {
                    throw new HttpRequestException("Simulated connection loss after the provider may have accepted the write.");
                }

                response = Json(HttpStatusCode.Created,
                    """{"customer":{"id":321,"reference":"test-customer-reference"}}""");
            }
            else if (path == "/subscriptions/lookup.json")
            {
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            else if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                if (_failSubscriptionCreate)
                {
                    throw new HttpRequestException("Simulated connection loss after the provider may have accepted the write.");
                }

                response = Json(HttpStatusCode.Created,
                    """{"subscription":{"id":987,"state":"active","product_price_in_cents":29900,"currency":"USD","current_period_ends_at":"2027-01-25T00:00:00Z","product":{"handle":"test-plan","name":"Test Plan"}}}""");
            }
            else
            {
                response = Json(HttpStatusCode.InternalServerError, "{}");
            }

            response.RequestMessage = request;
            return response;
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
        {
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
