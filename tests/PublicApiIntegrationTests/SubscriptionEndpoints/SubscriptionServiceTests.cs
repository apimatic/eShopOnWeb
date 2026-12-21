using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscriptionServiceTests
{
    private static readonly SubscriberIdentity Subscriber =
        new("demouser@microsoft.com", "demouser@microsoft.com", "demouser", "Customer");

    [TestMethod]
    public async Task Subscribe_CreatesEachProviderWriteOnceAndReturnsTheSameSubscription()
    {
        var subscriptionCreated = false;
        var (service, handler) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
                subscriptionCreated = true;
            if (path == "/subscriptions/lookup.json" && subscriptionCreated)
                return Json(HttpStatusCode.OK, """{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro Plan"},"product_price_in_cents":29900,"reference":"eshop-test"}}""");
            return ResponseFor(request, customerAlreadyWritten: subscriptionCreated);
        });

        var first = await service.SubscribeAsync(Guid.NewGuid(), Subscriber, "eshop-pro", CancellationToken.None);
        var second = await service.SubscribeAsync(Guid.NewGuid(), Subscriber, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json"));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"));
        var body = handler.Bodies.Last(b => b is not null && b.Contains("product_handle"));
        StringAssert.Contains(body!, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task Subscribe_SettlesUnknownCustomerWriteByReadingBackTheReference()
    {
        var customerWritten = false;
        var (service, handler) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                customerWritten = true;
                throw new HttpRequestException("connection reset after the provider acted");
            }
            return ResponseFor(request, customerAlreadyWritten: customerWritten);
        });

        var result = await service.SubscribeAsync(Guid.NewGuid(), Subscriber, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(99, result.Id);
        Assert.IsTrue(handler.Requests.Any(r => r.RequestUri!.AbsolutePath == "/customers/lookup.json"));
    }

    [TestMethod]
    public async Task Subscribe_SettlesUnknownSubscriptionWriteByReadingBackTheReference()
    {
        var subscriptionWritten = false;
        var (service, handler) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/subscriptions/lookup.json" && subscriptionWritten)
                return Json(HttpStatusCode.OK, """{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro Plan"},"product_price_in_cents":29900,"reference":"eshop-test"}}""");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                subscriptionWritten = true;
                throw new HttpRequestException("connection reset after the provider acted");
            }
            return ResponseFor(request, customerAlreadyWritten: true);
        });

        var result = await service.SubscribeAsync(Guid.NewGuid(), Subscriber, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(99, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"));
    }

    private static HttpResponseMessage ResponseFor(HttpRequestMessage request, bool customerAlreadyWritten = false)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path switch
        {
            _ when path.EndsWith("/products.json") => Json(HttpStatusCode.OK,
                """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","default_product_price_point_id":123,"require_credit_card":false}}]"""),
            "/customers/lookup.json" => customerAlreadyWritten
                ? Json(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""")
                : Json(HttpStatusCode.NotFound, "{}"),
            "/customers.json" => Json(HttpStatusCode.OK,
                """{"customer":{"id":42,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}"""),
            "/subscriptions/lookup.json" => Json(HttpStatusCode.NotFound, "{}"),
            "/subscriptions.json" => Json(HttpStatusCode.OK,
                """{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro Plan"},"product_price_in_cents":29900,"reference":"eshop-test"}}"""),
            _ => Json(HttpStatusCode.NotFound, "{}")
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (SubscriptionService Service, StubHandler Handler) CreateService(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.Site = "test-site";
        var client = new MaxioAdvancedBilling.MaxioAdvancedBillingClient(new HttpClient(handler), options);

        var dbOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("subscriptions-" + Guid.NewGuid())
            .Options;
        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        });
        var service = new SubscriptionService(client, new CatalogContext(dbOptions), settings,
            NullLogger<SubscriptionService>.Instance);
        return (service, handler);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
            var response = _responder(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
