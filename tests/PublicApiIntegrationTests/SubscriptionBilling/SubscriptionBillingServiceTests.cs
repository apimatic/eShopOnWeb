using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

/// <summary>
/// Exercises the SDK through its HttpClient seam: no real Maxio traffic, but the real SDK
/// serialization, error types and retry behaviour are in play.
/// </summary>
[TestClass]
public class SubscriptionBillingServiceTests
{
    private const string CustomerReference = "eshop:demouser@microsoft.com";
    private const string SubscriptionReference = "eshop-sub:demouser@microsoft.com:eshop-pro";
    private const string UserName = "demouser@microsoft.com";

    [TestMethod]
    public async Task AmbiguousCustomerWrite_IsReconciledByReference()
    {
        var handler = new QueueHandler(
            Json("[]"),                                                       // ListCustomers: none
            Throw(new HttpRequestException("connection reset")),              // CreateCustomer
            Json($"[{Customer(CustomerReference)}]"),                          // re-read: customer landed
            Json($"[{Family()}]"),                                             // ListProductFamilies
            Json($"[{Product()}]"),                                            // ListProductsForProductFamily
            Json(string.Empty, HttpStatusCode.NotFound),                              // FindSubscription: none
            Json(Subscription()));                                             // CreateSubscription

        var (service, db) = CreateService(handler);
        var result = await service.SubscribeAsync(UserName, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(95819487, result.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post
            && r.RequestUri!.AbsolutePath.Contains("customer", StringComparison.OrdinalIgnoreCase)));
        var claim = await db.SubscriptionClaims.SingleAsync(c => c.Key == "customer:" + CustomerReference);
        Assert.AreEqual(SubscriptionClaimStatus.Completed, claim.Status);
    }

    [TestMethod]
    public async Task AmbiguousSubscriptionWrite_IsReconciledByReference()
    {
        var handler = new QueueHandler(
            Json($"[{Customer(CustomerReference)}]"),
            Json($"[{Family()}]"),
            Json($"[{Product()}]"),
            Json(string.Empty, HttpStatusCode.NotFound),
            Throw(new HttpRequestException("connection reset")),              // CreateSubscription
            Json(Subscription()));                                             // FindSubscription after failure

        var (service, db) = CreateService(handler);
        var result = await service.SubscribeAsync(UserName, "eshop-pro", CancellationToken.None);

        Assert.AreEqual("active", result.State);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
        var claim = await db.SubscriptionClaims.SingleAsync(c => c.Key == "subscription:" + SubscriptionReference);
        Assert.AreEqual(SubscriptionClaimStatus.Completed, claim.Status);
    }

    [TestMethod]
    public async Task DuplicateSubscribe_ReturnsExistingSubscriptionWithoutSecondWrite()
    {
        var handler = new QueueHandler(
            Json($"[{Customer(CustomerReference)}]"),
            Json($"[{Family()}]"),
            Json($"[{Product()}]"),
            Json(string.Empty, HttpStatusCode.NotFound),
            Json(Subscription()),                                              // first CreateSubscription
            Json($"[{Family()}]"),                                             // second call: plans
            Json($"[{Product()}]"),
            Json(Subscription()));                                             // second call: FindSubscription

        var (service, _) = CreateService(handler);
        var first = await service.SubscribeAsync(UserName, "eshop-pro", CancellationToken.None);
        var second = await service.SubscribeAsync(UserName, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ProviderRejection_MapsToTypedStatusAndReleasesClaim()
    {
        var handler = new QueueHandler(
            Json($"[{Customer(CustomerReference)}]"),
            Json($"[{Family()}]"),
            Json($"[{Product()}]"),
            Json(string.Empty, HttpStatusCode.NotFound),
            Json("{\"errors\":[\"bad plan\"]}", HttpStatusCode.UnprocessableEntity));

        var (service, db) = CreateService(handler);
        var ex = await Assert.ThrowsExceptionAsync<MaxioBillingException>(
            () => service.SubscribeAsync(UserName, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        StringAssert.Contains(ex.Message, "bad plan");
        var claim = await db.SubscriptionClaims.SingleAsync(c => c.Key == "subscription:" + SubscriptionReference);
        Assert.AreEqual(SubscriptionClaimStatus.Released, claim.Status);
    }

    private static (SubscriptionBillingService Service, CatalogContext Db) CreateService(QueueHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "placeholder", Password = "x" }
            });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("subscriptions-" + Guid.NewGuid())
            .Options);
        var settings = new MaxioSettings
        {
            ApiKey = "placeholder",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe"
        };
        var service = new SubscriptionBillingService(
            client, db, settings, NullLogger<SubscriptionBillingService>.Instance, TimeSpan.FromSeconds(10));
        return (service, db);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Json(
        string body, HttpStatusCode status = HttpStatusCode.OK) =>
        _ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };

    private static Func<HttpRequestMessage, HttpResponseMessage> Throw(Exception exception) =>
        _ => throw exception;

    private static string Customer(string reference) =>
        $"{{\"customer\":{{\"id\":123,\"email\":\"{UserName}\",\"reference\":\"{reference}\"," +
        "\"first_name\":\"Demo\",\"last_name\":\"User\"}}";

    private static string Family() =>
        "{\"product_family\":{\"id\":3023074,\"handle\":\"eshop-subscribe\"}}";

    private static string Product() =>
        "{\"product\":{\"id\":7126957,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"," +
        "\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}";

    private static string Subscription() =>
        "{\"subscription\":{\"id\":95819487,\"reference\":\"" + SubscriptionReference + "\"," +
        "\"state\":\"active\",\"product_price_in_cents\":29900," +
        "\"current_period_ends_at\":\"2027-01-21T07:41:38+05:00\"," +
        "\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"}}}";

    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses;

        public QueueHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) =>
            _responses = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responses);

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("Unexpected SDK request: " + request.RequestUri);
            }

            var response = _responses.Dequeue()(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
