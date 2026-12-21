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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private const string PlanJson =
        "{\"product\":{\"id\":1,\"name\":\"Pro Plan\",\"handle\":\"plan-pro\"," +
        "\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}";

    private const string SubscriptionJson =
        "{\"subscription\":{\"id\":77,\"reference\":\"eshop:subscription:user@example.com:plan-pro\"," +
        "\"state\":\"active\",\"product_price_in_cents\":29900," +
        "\"current_period_ends_at\":\"2027-01-21T00:00:00Z\"," +
        "\"product\":{\"handle\":\"plan-pro\",\"name\":\"Pro Plan\"}}}";

    [TestMethod]
    public void Settings_RejectBlankCredentialsAndBadBaseUrl()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            MaxioSettingsValidation.EnsureValid(new MaxioSettings()));

        Assert.ThrowsException<InvalidOperationException>(() =>
            MaxioSettingsValidation.EnsureValid(new MaxioSettings
            {
                ApiKey = "key", Subdomain = "site", ProductFamilyHandle = "family", BaseUrl = "not-a-url"
            }));

        MaxioSettingsValidation.EnsureValid(new MaxioSettings
        {
            ApiKey = "key", Subdomain = "site", ProductFamilyHandle = "family"
        });
    }

    [TestMethod]
    public async Task Plans_AreMappedAndTruncationIsReported()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            "[" + string.Join(",", Enumerable.Repeat(PlanJson, 200)) + "]"));
        var service = CreateService(handler);

        var result = await service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.IsTrue(result.Truncated, "hitting the application page cap must be visible to the caller");
        Assert.AreEqual(2000, result.Plans.Count);
        Assert.AreEqual("plan-pro", result.Plans[0].Handle);
        Assert.AreEqual(299m, result.Plans[0].Price);
        Assert.IsTrue(handler.Requests.All(r =>
            r.RequestUri!.AbsolutePath.Contains("/product_families/handle%3Atest-family/products.json")));
    }

    [TestMethod]
    public async Task AmbiguousCustomerWrite_IsReconciledByReference()
    {
        var customerLookups = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (path.Contains("/customers/lookup.json"))
            {
                return Json(++customerLookups == 1
                    ? HttpStatusCode.NotFound
                    : HttpStatusCode.OK,
                    "{\"customer\":{\"id\":100,\"reference\":\"eshop:customer:user@example.com\"}}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                // The connection dies after Maxio may have created the customer.
                throw new HttpRequestException("connection reset");
            }

            if (path.Contains("/subscriptions/lookup.json"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            throw new InvalidOperationException("Unexpected request: " + path);
        });
        var service = CreateService(handler);

        var subscription = await service.SubscribeAsync(
            "user@example.com", "user@example.com", "plan-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(77, subscription.Id);
        Assert.AreEqual(2, customerLookups, "the ambiguous create must be re-read by reference");
        Assert.AreEqual(1, handler.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
    }

    [TestMethod]
    public async Task AmbiguousSubscriptionWrite_IsReconciledByReference()
    {
        var subscriptionLookups = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (path.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.OK,
                    "{\"customer\":{\"id\":100,\"reference\":\"eshop:customer:user@example.com\"}}");
            }

            if (path.Contains("/subscriptions/lookup.json"))
            {
                return Json(++subscriptionLookups == 1
                    ? HttpStatusCode.NotFound
                    : HttpStatusCode.OK, SubscriptionJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                // The connection dies after Maxio may have created the subscription.
                throw new HttpRequestException("connection reset");
            }

            throw new InvalidOperationException("Unexpected request: " + path);
        });
        var service = CreateService(handler);

        var subscription = await service.SubscribeAsync(
            "user@example.com", "user@example.com", "plan-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(77, subscription.Id);
        Assert.AreEqual(2, subscriptionLookups, "the ambiguous create must be re-read by reference");
        Assert.AreEqual(1, handler.Requests.Count(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
    }

    private static MaxioSubscriptionService CreateService(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });

        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        return new MaxioSubscriptionService(client, db, new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        }, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
