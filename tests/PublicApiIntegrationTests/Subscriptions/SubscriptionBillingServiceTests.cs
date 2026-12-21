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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace PublicApiIntegrationTests.Subscriptions;

/// <summary>
/// Tests at the SDK's HttpClient seam: no live Maxio traffic. These cover the
/// ambiguous-write paths (a connection fails after the provider may have acted)
/// and the double-click claim.
/// </summary>
[TestClass]
public class SubscriptionBillingServiceTests
{
    private const string UserId = "user-1";
    private const string UserEmail = "user@example.com";
    private const string PlanHandle = "test-pro";

    private const string PlansJson = """
        [{"product":{"id":1,"handle":"test-pro","name":"Test Pro","price_in_cents":29900,
          "interval":1,"interval_unit":"month","require_credit_card":false}}]
        """;

    private const string CustomerJson = """
        {"customer":{"id":42,"email":"user@example.com","reference":"eshop-user-user-1"}}
        """;

    private const string SubscriptionJson = """
        {"subscription":{"id":77,"reference":"eshop-sub-user-1-test-pro","state":"active",
          "product":{"id":1,"handle":"test-pro","name":"Test Pro"},"product_price_in_cents":29900,
          "current_period_ends_at":"2027-01-21T04:54:42+00:00","customer":{"id":42}}}
        """;

    [TestMethod]
    public async Task CreateCustomerConnectionFailureIsSettledByReferenceLookup()
    {
        var customerLookups = 0;
        var (service, handler, db) = CreateService((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/products.json"))
            {
                return Ok(PlansJson);
            }
            if (path.Contains("/customers/lookup.json"))
            {
                return ++customerLookups == 1 ? Status(HttpStatusCode.NotFound) : Ok(CustomerJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset after sending");
            }
            if (path.Contains("/subscriptions/lookup.json"))
            {
                return Status(HttpStatusCode.NotFound);
            }
            return Ok(SubscriptionJson);
        });

        var result = await service.SubscribeAsync(UserId, UserEmail, PlanHandle, CancellationToken.None);

        Assert.AreEqual(77, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(299m, result.Price);
        Assert.AreEqual(42, result.CustomerId);
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method == "POST" && c.Path.EndsWith("/customers.json")));
        Assert.AreEqual(ClaimStates.Completed,
            (await db.MaxioCustomerClaims.FindAsync(new object[] { UserId }))?.State);
    }

    [TestMethod]
    public async Task CreateSubscriptionConnectionFailureIsSettledByReferenceLookup()
    {
        var subscriptionLookups = 0;
        var (service, handler, db) = CreateService((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/products.json")) return Ok(PlansJson);
            if (path.Contains("/customers/lookup.json")) return Status(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json")) return Ok(CustomerJson, HttpStatusCode.Created);
            if (path.Contains("/subscriptions/lookup.json"))
            {
                return ++subscriptionLookups == 1 ? Status(HttpStatusCode.NotFound) : Ok(SubscriptionJson);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                throw new HttpRequestException("connection reset after sending");
            }
            return Status(HttpStatusCode.NotFound);
        });

        var result = await service.SubscribeAsync(UserId, UserEmail, PlanHandle, CancellationToken.None);

        Assert.AreEqual(77, result.Id);
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method == "POST" && c.Path.EndsWith("/subscriptions.json")));
        Assert.AreEqual(ClaimStates.Completed,
            (await db.SubscriptionClaims.FindAsync(new object[] { UserId, PlanHandle }))?.State);
    }

    [TestMethod]
    public async Task DoubleSubscribeReachesTheProviderOnlyOnce()
    {
        var subscriptionPosts = 0;
        var created = false;
        var (service, handler, _) = CreateService((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/products.json")) return Ok(PlansJson);
            if (path.Contains("/customers/lookup.json"))
            {
                return created ? Ok(CustomerJson) : Status(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                created = true;
                return Ok(CustomerJson, HttpStatusCode.Created);
            }
            if (path.Contains("/subscriptions/lookup.json"))
            {
                return subscriptionPosts > 0 ? Ok(SubscriptionJson) : Status(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                Interlocked.Increment(ref subscriptionPosts);
                Thread.Sleep(150); // overlap the two callers before the claim is completed
                return Ok(SubscriptionJson, HttpStatusCode.Created);
            }
            return Status(HttpStatusCode.NotFound);
        });

        var first = service.SubscribeAsync(UserId, UserEmail, PlanHandle, CancellationToken.None);
        var second = service.SubscribeAsync(UserId, UserEmail, PlanHandle, CancellationToken.None);
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, subscriptionPosts);
        Assert.AreEqual(results[0].Id, results[1].Id);
        Assert.AreEqual(1, handler.Calls.Count(c => c.Method == "POST" && c.Path.EndsWith("/customers.json")));
    }

    private static (SubscriptionBillingService Service, StubHandler Handler, CatalogContext Db) CreateService(
        Func<HttpRequestMessage, string, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });

        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("subscription-tests-" + Guid.NewGuid())
            .Options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };
        var service = new SubscriptionBillingService(
            client, settings, db, NullLogger<SubscriptionBillingService>.Instance);
        return (service, handler, db);
    }

    private static HttpResponseMessage Ok(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new StringContent(string.Empty) };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public List<(string Method, string Path)> Calls { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) =>
            _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath));
            var response = _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }
}
