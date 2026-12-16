using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace PublicApiIntegrationTests.PaymentEndpoints;

[TestClass]
public class PayPalPaymentServiceTests
{
    private const string TokenJson = "{\"access_token\":\"test-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}";

    [TestMethod]
    public async Task FulfilRenewsStaleAuthorizationAndCaptures()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/oauth2/token")
            {
                return Json(HttpStatusCode.OK, TokenJson);
            }

            if (path.EndsWith("/capture", StringComparison.Ordinal))
            {
                if (path.Contains("/OLD-AUTH/", StringComparison.Ordinal))
                {
                    return Json(HttpStatusCode.UnprocessableEntity,
                        "{\"name\":\"UNPROCESSABLE_ENTITY\",\"message\":\"Authorization expired\",\"debug_id\":\"debug-1\",\"details\":[{\"issue\":\"AUTHORIZATION_EXPIRED\"}]}");
                }

                return Json(HttpStatusCode.Created,
                    "{\"id\":\"CAP-1\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"19.50\"},\"seller_receivable_breakdown\":{\"gross_amount\":{\"currency_code\":\"USD\",\"value\":\"19.50\"},\"paypal_fee\":{\"currency_code\":\"USD\",\"value\":\"1.00\"},\"net_amount\":{\"currency_code\":\"USD\",\"value\":\"18.50\"}}}");
            }

            if (path.EndsWith("/reauthorize", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.Created,
                    "{\"id\":\"NEW-AUTH\",\"status\":\"CREATED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"19.50\"},\"expiration_time\":\"2027-01-15T00:00:00Z\"}");
            }

            return Json(HttpStatusCode.NotFound, "{\"name\":\"NOT_FOUND\",\"message\":\"unexpected\",\"debug_id\":\"debug-x\"}");
        });

        var service = CreateService(handler, out var context);
        await SeedAuthorizedOrderAsync(context, "OLD-AUTH");

        var view = await service.FulfilOrderAsync(1, CancellationToken.None);

        Assert.AreEqual(OrderStatuses.Fulfilled, view.Order.Status);
        Assert.AreEqual(OrderStatuses.Captured, view.Order.PaymentStatus);
        Assert.AreEqual("NEW-AUTH", view.Order.AuthorizationId);
        Assert.AreEqual("CAP-1", view.Order.CaptureId);
        Assert.AreEqual(19.50m, view.Order.CapturedAmount);
        Assert.AreEqual(1.00m, view.Order.PayPalFee);
        Assert.AreEqual(18.50m, view.Order.NetAmount);
        Assert.AreEqual(1, handler.Requests.FindAll(r => r.RequestUri!.AbsolutePath.EndsWith("/reauthorize", StringComparison.Ordinal)).Count);
        Assert.AreEqual(2, handler.Requests.FindAll(r => r.RequestUri!.AbsolutePath.EndsWith("/capture", StringComparison.Ordinal)).Count);
    }

    [TestMethod]
    public async Task FulfilReportsActionableErrorWhenAuthorizationCannotBeRenewed()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/oauth2/token")
            {
                return Json(HttpStatusCode.OK, TokenJson);
            }

            if (path.EndsWith("/capture", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    "{\"name\":\"UNPROCESSABLE_ENTITY\",\"message\":\"Authorization expired\",\"debug_id\":\"debug-1\",\"details\":[{\"issue\":\"AUTHORIZATION_EXPIRED\"}]}");
            }

            if (path.EndsWith("/reauthorize", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    "{\"name\":\"UNPROCESSABLE_ENTITY\",\"message\":\"Reauthorization window expired\",\"debug_id\":\"debug-2\",\"details\":[{\"issue\":\"MAX_REAUTHORIZATION_ATTEMPTS_EXCEEDED\"}]}");
            }

            return Json(HttpStatusCode.NotFound, "{\"name\":\"NOT_FOUND\",\"message\":\"unexpected\",\"debug_id\":\"debug-x\"}");
        });

        var service = CreateService(handler, out var context);
        await SeedAuthorizedOrderAsync(context, "OLD-AUTH");

        var exception = await Assert.ThrowsExceptionAsync<PaymentOperationException>(
            () => service.FulfilOrderAsync(1, CancellationToken.None));

        Assert.AreEqual(409, exception.StatusCode);
        StringAssert.Contains(exception.Message, "can no longer be renewed");
        StringAssert.Contains(exception.Message, "new order");
    }

    [TestMethod]
    public async Task SaveCardSettlesUnknownConnectionOutcomeByResendingSameRequestId()
    {
        var vaultAttempts = 0;
        var requestIds = new List<string?>();
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/oauth2/token")
            {
                return Json(HttpStatusCode.OK, TokenJson);
            }

            if (path == "/v3/vault/payment-tokens")
            {
                vaultAttempts++;
                requestIds.Add(request.Headers.TryGetValues("PayPal-Request-Id", out var values) ? string.Join(",", values) : null);
                if (vaultAttempts == 1)
                {
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.Created,
                    "{\"id\":\"VAULT-1\",\"payment_source\":{\"card\":{\"name\":\"Test Shopper\",\"last_digits\":\"1111\",\"brand\":\"VISA\",\"expiry\":\"2030-12\"}}}");
            }

            return Json(HttpStatusCode.NotFound, "{\"name\":\"NOT_FOUND\",\"message\":\"unexpected\",\"debug_id\":\"debug-x\"}");
        });

        var service = CreateService(handler, out _);
        var paymentMethod = await service.SaveCardAsync(new CreateSavedCardCommand
        {
            CardNumber = "4111111111111111",
            Expiry = "2030-12",
            Cvv = "123",
            CardholderName = "Test Shopper"
        }, CancellationToken.None);

        Assert.AreEqual(2, vaultAttempts);
        Assert.AreEqual("VAULT-1", paymentMethod.CardId);
        Assert.AreEqual("1111", paymentMethod.Last4);
        Assert.AreEqual("VISA", paymentMethod.Brand);
        Assert.IsFalse(string.IsNullOrWhiteSpace(requestIds[0]));
        Assert.AreEqual(requestIds[0], requestIds[1]);
    }

    private static PayPalPaymentService CreateService(StubHandler handler, out CatalogContext context)
    {
        context = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new PayPalServerSdkClient(httpClient, new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-client", ClientSecret = "test-secret" },
            Timeout = TimeSpan.FromSeconds(10),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
        });

        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.Name, "shopper@test.com") },
                    "Test"))
            }
        };

        return new PayPalPaymentService(
            client,
            Options.Create(new PayPalSettings
            {
                ClientId = "test-client",
                ClientSecret = "test-secret",
                Environment = "sandbox",
                Currency = "USD"
            }),
            context,
            httpContextAccessor,
            NullLogger<PayPalPaymentService>.Instance,
            TimeProvider.System);
    }

    private static async Task SeedAuthorizedOrderAsync(CatalogContext context, string authorizationId)
    {
        var item = new OrderItem(new CatalogItemOrdered(1, "Test item", "image.png"), 19.50m, 1);
        var order = new Order(
            "shopper@test.com",
            new Address("1 Main St", "Redmond", "WA", "US", "98052"),
            new List<OrderItem> { item });
        order.SetPayPalOrderId("PP-ORDER-1");
        order.SetPaymentAuthorized(
            authorizationId,
            "CREATED",
            DateTimeOffset.UtcNow.AddDays(20),
            DateTimeOffset.UtcNow,
            null,
            "card");
        context.Orders.Add(order);
        await context.SaveChangesAsync();
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}



