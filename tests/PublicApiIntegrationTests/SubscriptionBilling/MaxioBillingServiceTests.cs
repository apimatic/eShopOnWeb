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
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

/// <summary>
/// Tests the Maxio boundary through the SDK's HttpClient seam: no network,
/// no live credentials, and every outgoing request is observable.
/// </summary>
[TestClass]
public class MaxioBillingServiceTests
{
    private const string OnePlan =
        """
        [{"product":{"id":1,"handle":"plan-a","name":"Plan A","price_in_cents":2900,
        "interval":1,"interval_unit":"month","require_credit_card":false}}]
        """;

    private const string OneSubscription =
        """
        {"subscription":{"id":4242,"reference":"eshopweb:subscription:tester",
        "state":"active","product_price_in_cents":29900,"current_period_ends_at":"2027-01-21T00:00:00Z",
        "product":{"handle":"plan-a","name":"Plan A"}}}
        """;

    [TestMethod]
    public async Task ListPlansExcludesPlansThatRequirePayment()
    {
        const string plans =
            """
            [{"product":{"handle":"card-only","name":"Card Only","price_in_cents":100,
            "interval":1,"interval_unit":"month","require_credit_card":true}},
            {"product":{"handle":"plan-a","name":"Plan A","price_in_cents":2900,
            "interval":1,"interval_unit":"month","require_credit_card":false}}]
            """;
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, plans));
        var service = ServiceFor(handler);

        var result = await service.ListPlansAsync(CancellationToken.None);

        Assert.AreEqual(1, result.Plans.Count);
        Assert.AreEqual("plan-a", result.Plans[0].Handle);
        Assert.AreEqual(29m, result.Plans[0].Price);
        Assert.IsFalse(result.IsPartial);
    }

    [TestMethod]
    public async Task CreateSubscriptionSendsNoPaymentFields()
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("subscriptions"))
            {
                return Json(HttpStatusCode.Created, OneSubscription);
            }

            return Json(HttpStatusCode.OK, OneSubscription);
        });
        var service = ServiceFor(handler);

        var result = await service.CreateSubscriptionAsync(
            77, "plan-a", "eshopweb:subscription:tester", DateTimeOffset.UtcNow.AddMonths(1), CancellationToken.None);

        Assert.AreEqual(4242, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(299m, result.Price);
        var createBody = handler.Bodies.First(body =>
            requestForBody(handler, body).Method == HttpMethod.Post);
        Assert.IsFalse(createBody.Contains("payment_profile", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(createBody.Contains("credit_card", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task AmbiguousSubscriptionWriteIsSettledByReferenceLookup()
    {
        var createAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                createAttempts++;
                throw new HttpRequestException("connection reset after send");
            }

            return Json(HttpStatusCode.OK, OneSubscription);
        });
        var service = ServiceFor(handler);

        var result = await service.CreateSubscriptionAsync(
            77, "plan-a", "eshopweb:subscription:tester", DateTimeOffset.UtcNow.AddMonths(1), CancellationToken.None);

        Assert.AreEqual(4242, result.Id);
        Assert.AreEqual(1, createAttempts, "a failed write must not be resent before reconciliation");
        Assert.IsTrue(handler.Requests.Any(request =>
            request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains("reference")));
    }

    [TestMethod]
    public async Task DuplicateProviderReferenceIsAdoptedRatherThanReported()
    {
        var handler = new StubHandler(request =>
            request.Method == HttpMethod.Post
                ? Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Reference: must be unique\"]}")
                : Json(HttpStatusCode.OK, OneSubscription));
        var service = ServiceFor(handler);

        var result = await service.CreateSubscriptionAsync(
            77, "plan-a", "eshopweb:subscription:tester", DateTimeOffset.UtcNow.AddMonths(1), CancellationToken.None);

        Assert.AreEqual(4242, result.Id);
        Assert.AreEqual(1, handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task AmbiguousCustomerWriteIsSettledByReferenceLookup()
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("connection reset after send");
            }

            return Json(HttpStatusCode.OK, "{\"customer\":{\"id\":123,\"reference\":\"eshopweb:customer:tester\"}}");
        });
        var service = ServiceFor(handler);

        var customerId = await service.EnsureCustomerAsync(
            "eshopweb:customer:tester", "tester@example.com", CancellationToken.None);

        Assert.AreEqual(123, customerId);
    }

    private static HttpRequestMessage requestForBody(StubHandler handler, string body)
    {
        var index = handler.Bodies.IndexOf(body);
        return handler.Requests[index];
    }

    private static MaxioBillingService ServiceFor(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-only-placeholder", Password = "x" },
            Environment = ServerEnvironment.Us,
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5)
        };
        options.Server.Production.Us.BaseUrl = "http://localhost";

        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-only-placeholder",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };
        return new MaxioBillingService(client, settings, NullLogger<MaxioBillingService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string> Bodies { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null
                ? string.Empty
                : request.Content.ReadAsStringAsync().Result);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
