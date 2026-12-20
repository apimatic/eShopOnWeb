using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    private const string User = "subscriber@example.com";
    private const string Plan = "basic-plan";

    [TestMethod]
    public async Task DoubleSubmitCreatesOneCustomerAndOneSubscription()
    {
        var handler = new StubHandler();
        var (service, _) = CreateService(handler);

        var first = await service.SubscribeAsync(User, Plan, CancellationToken.None);
        var second = await service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual("active", first.State);
        Assert.IsTrue(first.NextBillingAt.HasValue);
    }

    [TestMethod]
    public async Task AccountViewUsesClaimWhenMaxioCustomerListIsEmpty()
    {
        var handler = new StubHandler();
        var (service, _) = CreateService(handler);
        var subscribed = await service.SubscribeAsync(User, Plan, CancellationToken.None);

        var mine = await service.GetMySubscriptionsAsync(User, CancellationToken.None);

        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(subscribed.Id, mine[0].Id);
    }

    [TestMethod]
    public async Task UncertainCreateIsReconciledInsteadOfReportedAsFailure()
    {
        var handler = new StubHandler { FailCreateSubscription = true };
        var (service, db) = CreateService(handler);

        var details = await service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.AreEqual(500, details.Id);
        var claim = await db.SubscriptionClaims.AsNoTracking().SingleAsync(
            c => c.Key == "subscription:" + User + ":" + Plan);
        Assert.AreEqual(SubscriptionClaim.Completed, claim.Status);
    }

    [TestMethod]
    public async Task UncertainCustomerCreateIsReconciledByReference()
    {
        var handler = new StubHandler { FailCreateCustomer = true };
        var (service, db) = CreateService(handler);

        var details = await service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.AreEqual(500, details.Id);
        var claim = await db.SubscriptionClaims.AsNoTracking().SingleAsync(
            c => c.Key == "customer:" + User);
        Assert.AreEqual(100, claim.MaxioCustomerId);
        Assert.AreEqual(SubscriptionClaim.Completed, claim.Status);
    }

    [TestMethod]
    public async Task ProviderRejectionReleasesClaimAndAllowsRetry()
    {
        var handler = new StubHandler { RejectFirstCustomer = true };
        var (service, _) = CreateService(handler);

        var rejection = await Assert.ThrowsExceptionAsync<SubscriptionGatewayException>(
            () => service.SubscribeAsync(User, Plan, CancellationToken.None));
        Assert.AreEqual(SubscriptionFailureKind.InvalidRequest, rejection.Kind);

        var retry = await service.SubscribeAsync(User, Plan, CancellationToken.None);
        Assert.AreEqual(500, retry.Id);
        Assert.IsTrue(handler.Count(HttpMethod.Post, "/customers.json") >= 1);
    }

    [TestMethod]
    public async Task PlanOutsideBrowseCatalogIsRejectedBeforeWrite()
    {
        var handler = new StubHandler();
        var (service, _) = CreateService(handler);

        var rejection = await Assert.ThrowsExceptionAsync<SubscriptionGatewayException>(
            () => service.SubscribeAsync(User, "unknown-plan", CancellationToken.None));

        Assert.AreEqual(SubscriptionFailureKind.InvalidRequest, rejection.Kind);
        Assert.AreEqual(0, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    private static (SubscriptionService Service, CatalogContext Db) CreateService(StubHandler handler)
    {
        var clientOptions = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-placeholder", Password = "x" },
            Environment = ServerEnvironment.Us
        };
        clientOptions.Server.Production.Us.Site = "stub-site";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), clientOptions);

        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("subscriptions-" + Guid.NewGuid())
            .Options);
        var options = new MaxioOptions
        {
            ApiKey = "test-placeholder",
            Subdomain = "stub-site",
            ProductFamilyHandle = "stub-family"
        };
        return (new SubscriptionService(client, db, Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<SubscriptionService>.Instance), db);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly List<HttpRequestMessage> _requests = new();
        private bool _subscriptionExists;

        public bool FailCreateSubscription { get; init; }
        public bool FailCreateCustomer { get; init; }
        public bool RejectFirstCustomer { get; set; }
        private bool _createAttempted;
        private bool _customerAttempted;

        public int Count(HttpMethod method, string path) =>
            _requests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.EndsWith(path, StringComparison.Ordinal));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            _requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage response;

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                response = Json(HttpStatusCode.OK, """
                    [{"product":{"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,
                      "interval":1,"interval_unit":"month","default_product_price_point_id":10,
                      "product_price_point_id":10}}]
                    """);
            }
            else if (request.Method == HttpMethod.Get && path.EndsWith("/price_points.json", StringComparison.Ordinal))
            {
                response = Json(HttpStatusCode.OK, """
                    {"price_points":[{"id":10,"handle":"pp-basic","name":"Default",
                      "price_in_cents":2900,"type":"default","interval":1,"interval_unit":"month"}]}
                    """);
            }
            else if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                response = _customerAttempted
                    ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":100,\"reference\":\"eshop:" + User + "\"}}")
                    : Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
            }
            else if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                _customerAttempted = true;
                if (FailCreateCustomer)
                    throw new HttpRequestException("connection reset before response");
                if (RejectFirstCustomer)
                {
                    RejectFirstCustomer = false;
                    response = Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"rejected\"]}");
                }
                else
                {
                    response = Json(HttpStatusCode.Created, "{\"customer\":{\"id\":100,\"reference\":\"eshop:" + User + "\"}}");
                }
            }
            else if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                response = _createAttempted
                    ? Json(HttpStatusCode.OK, SubscriptionJson())
                    : Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
            }
            else if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                _createAttempted = true;
                if (FailCreateSubscription)
                {
                    // The provider acted before the connection died; the lookup now finds it.
                    _subscriptionExists = true;
                    throw new HttpRequestException("connection reset before response");
                }
                _subscriptionExists = true;
                response = Json(HttpStatusCode.Created, SubscriptionJson());
            }
            else if (request.Method == HttpMethod.Get && path.Contains("/subscriptions/", StringComparison.Ordinal))
            {
                response = _subscriptionExists
                    ? Json(HttpStatusCode.OK, SubscriptionJson())
                    : Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
            }
            else if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                response = Json(HttpStatusCode.OK, "[]");
            }
            else
            {
                throw new InvalidOperationException("Unexpected Maxio call: " + request.Method + " " + path);
            }

            response.RequestMessage = request;
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };

        private static string SubscriptionJson() => """
            {"subscription":{"id":500,"state":"active","reference":"eshop:subscriber@example.com:basic-plan",
             "product_price_in_cents":2900,"product_price_point_id":10,
             "product":{"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900},
             "current_period_ends_at":"2027-01-01T00:00:00Z","customer":{"id":100}}}
            """;
    }
}
