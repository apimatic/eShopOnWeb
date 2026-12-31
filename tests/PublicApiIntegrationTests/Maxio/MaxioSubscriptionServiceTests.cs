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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public sealed class MaxioSubscriptionServiceTests
{
    [TestMethod]
    public async Task CustomerCreateConnectionFailureDoesNotResendCreate()
    {
        var handler = new MaxioStubHandler(customerExists: false, failCustomerCreate: true);
        using var context = CreateContext();
        var service = CreateService(context, handler);

        var error = await Assert.ThrowsExceptionAsync<MaxioBillingException>(() =>
            service.SubscribeAsync(CreateUser(), "pro-plan", CancellationToken.None));

        Assert.AreEqual(503, error.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/customers.json", StringComparison.Ordinal)));
        Assert.AreEqual(0, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SubscriptionCreateConnectionFailureDoesNotResendCreate()
    {
        var handler = new MaxioStubHandler(customerExists: true, failSubscriptionCreate: true);
        using var context = CreateContext();
        var service = CreateService(context, handler);

        var error = await Assert.ThrowsExceptionAsync<MaxioBillingException>(() =>
            service.SubscribeAsync(CreateUser(), "pro-plan", CancellationToken.None));

        Assert.AreEqual(503, error.StatusCode);
        var createRequests = handler.Requests
            .Where(request => request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            .ToArray();
        Assert.AreEqual(1, createRequests.Length);
        Assert.IsTrue(createRequests[0].Body!.Contains("\"payment_collection_method\":\"invoice\"", StringComparison.Ordinal));
    }

    private static CatalogContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new CatalogContext(options);
    }

    private static ApplicationUser CreateUser() => new()
    {
        Id = "test-user",
        UserName = "shopper@example.test",
        Email = "shopper@example.test"
    };

    private static MaxioSubscriptionService CreateService(CatalogContext context, MaxioStubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new MaxioAdvancedBillingClientOptions().Logging with
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            }
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";

        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MaxioAdvancedBillingClient(httpClient, options);
        return new MaxioSubscriptionService(
            client,
            context,
            new MaxioSettings { ProductFamilyHandle = "test-family" },
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    private sealed class MaxioStubHandler : HttpMessageHandler
    {
        private readonly bool _customerExists;
        private readonly bool _failCustomerCreate;
        private readonly bool _failSubscriptionCreate;

        public MaxioStubHandler(
            bool customerExists,
            bool failCustomerCreate = false,
            bool failSubscriptionCreate = false)
        {
            _customerExists = customerExists;
            _failCustomerCreate = failCustomerCreate;
            _failSubscriptionCreate = failSubscriptionCreate;
        }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, path, body));

            if (path.EndsWith("/site.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"site":{"currency":"USD","test":true,"relationship_invoicing_enabled":false}}""");
            }

            if (path.Contains("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """[{"product":{"id":3,"handle":"pro-plan","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
            {
                return _customerExists
                    ? Json(HttpStatusCode.OK, """{"customer":{"id":17,"reference":"eshop-user-test-user","email":"shopper@example.test"}}""")
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                if (_failCustomerCreate)
                {
                    throw new HttpRequestException("Simulated connection reset.");
                }

                return Json(HttpStatusCode.OK, """{"customer":{"id":17,"reference":"eshop-user-test-user","email":"shopper@example.test"}}""");
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.NotFound, "{}");
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                if (_failSubscriptionCreate)
                {
                    throw new HttpRequestException("Simulated connection reset.");
                }

                return Json(HttpStatusCode.OK, """{"subscription":{"id":23,"reference":"eshop-subscription-test-user-pro-plan","state":"active","product_price_in_cents":29900,"currency":"USD","product":{"handle":"pro-plan","name":"Pro Plan"}}}""");
            }

            throw new InvalidOperationException($"Unexpected Maxio request {request.Method} {path}.");
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) => new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed record RecordedRequest(HttpMethod Method, string Path, string? Body);
}
