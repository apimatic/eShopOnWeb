using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentServiceUnknownOutcomeTests
{
    private static async Task<(PaymentService Service, CatalogContext Db, StubHandler Handler, int OrderId)> CreateAuthorizedOrderAsync(
        StubHandler handler,
        Action<Order>? configureOrder = null)
    {
        var db = CreateDb();
        db.CatalogItems.Add(new CatalogItem(1, 1, "desc", "item", 19.5m, "pic"));
        await db.SaveChangesAsync();

        var service = CreateService(db, handler);
        var created = await service.CreateOrderAsync(
            "buyer@example.com",
            new CreateOrderRequest
            {
                Items = [new OrderItemRequestDto { CatalogItemId = 1, Quantity = 2 }]
            },
            CancellationToken.None);

        var order = await db.Orders.Include(o => o.OrderItems).FirstAsync(o => o.Id == created.OrderId);
        order.SetPayPalOrderId("MOCKORDER");
        order.MarkAuthorized(
            "MOCKORDER",
            "AUTH1",
            "CREATED",
            DateTimeOffset.UtcNow.AddDays(1),
            DateTimeOffset.UtcNow);
        configureOrder?.Invoke(order);
        await db.SaveChangesAsync();
        return (service, db, handler, order.Id);
    }

    private static CatalogContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase($"payments-tests-{Guid.NewGuid():N}")
            .Options;
        return new CatalogContext(options);
    }

    private static PaymentService CreateService(CatalogContext db, StubHandler handler)
    {
        var options = new PayPalServerSdkClientOptions
        {
            Environment = ServerEnvironment.Sandbox,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false },
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test", ClientSecret = "test" }
        };
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new PayPalServerSdkClient(httpClient, options);
        var gateway = new PayPalGateway(client, NullLogger<PayPalGateway>.Instance);
        var settings = Options.Create(new PayPalSettings
        {
            ClientId = "test",
            ClientSecret = "test",
            Environment = "sandbox",
            Currency = "USD"
        });
        return new PaymentService(
            db,
            gateway,
            settings,
            new PaymentOperationCoordinator(),
            new FakeUriComposer(),
            NullLogger<PaymentService>.Instance);
    }

    [TestMethod]
    public async Task Fulfil_SettlesCapture_WhenCaptureConnectionDrops()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/capture", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v2/checkout/orders/MOCKORDER")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "MOCKORDER",
                  "status": "COMPLETED",
                  "purchase_units": [{
                    "payments": {
                      "captures": [{
                        "id": "CAP1",
                        "status": "COMPLETED",
                        "amount": { "currency_code": "USD", "value": "39.00" },
                        "seller_receivable_breakdown": {
                          "gross_amount": { "currency_code": "USD", "value": "39.00" },
                          "paypal_fee": { "currency_code": "USD", "value": "1.50" },
                          "net_amount": { "currency_code": "USD", "value": "37.50" }
                        }
                      }]
                    }
                  }]
                }
                """);
            }
            return null;
        });

        var (service, _, _, orderId) = await CreateAuthorizedOrderAsync(handler);
        var result = await service.FulfilOrderAsync(orderId, CancellationToken.None);

        Assert.AreEqual("Captured", result.PaymentStatus);
        Assert.AreEqual("CAP1", result.PayPalCaptureId);
        Assert.AreEqual(39.0m, result.CapturedAmount);
        Assert.AreEqual(1.5m, result.PayPalFee);
        Assert.AreEqual(37.5m, result.NetAmount);
    }

    [TestMethod]
    public async Task Pay_SettlesAuthorization_WhenAuthorizeConnectionDrops()
    {
        var createCalls = 0;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v2/checkout/orders")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "MOCKORDER",
                  "status": "APPROVED",
                  "purchase_units": [{ "reference_id": "default" }]
                }
                """);
            }
            if (request.Method == HttpMethod.Post && path == "/v2/checkout/orders/MOCKORDER/authorize")
            {
                Interlocked.Increment(ref createCalls);
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v2/checkout/orders/MOCKORDER")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "MOCKORDER",
                  "status": "COMPLETED",
                  "purchase_units": [{
                    "payments": {
                      "authorizations": [{
                        "id": "AUTH1",
                        "status": "CREATED",
                        "amount": { "currency_code": "USD", "value": "39.00" },
                        "expiration_time": "2099-01-01T00:00:00Z"
                      }]
                    }
                  }]
                }
                """);
            }
            return null;
        });

        var db = CreateDb();
        db.CatalogItems.Add(new CatalogItem(1, 1, "desc", "item", 19.5m, "pic"));
        await db.SaveChangesAsync();
        var service = CreateService(db, handler);
        var created = await service.CreateOrderAsync(
            "buyer@example.com",
            new CreateOrderRequest { Items = [new OrderItemRequestDto { CatalogItemId = 1, Quantity = 2 }] },
            CancellationToken.None);

        var result = await service.PayOrderAsync(
            "buyer@example.com",
            created.OrderId,
            new PayOrderRequest
            {
                Card = new CardDetailsRequest
                {
                    Name = "Test Shopper",
                    Number = "4111111111111111",
                    Expiry = "2030-12",
                    SecurityCode = "123"
                }
            },
            CancellationToken.None);

        Assert.AreEqual("Authorized", result.PaymentStatus);
        Assert.AreEqual("AUTH1", result.PayPalAuthorizationId);
        Assert.AreEqual(1, createCalls);
    }

    [TestMethod]
    public async Task Refund_SettlesRefund_WhenRefundConnectionDrops()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/refund", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v2/checkout/orders/MOCKORDER")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "MOCKORDER",
                  "status": "COMPLETED",
                  "purchase_units": [{
                    "payments": {
                      "refunds": [{
                        "id": "REF1",
                        "status": "COMPLETED",
                        "amount": { "currency_code": "USD", "value": "10.00" }
                      }]
                    }
                  }]
                }
                """);
            }
            return null;
        });

        var (service, _, _, orderId) = await CreateAuthorizedOrderAsync(handler, order =>
        {
            order.MarkCaptured("CAP1", "COMPLETED", 39m, 1.5m, 37.5m, DateTimeOffset.UtcNow);
        });

        var result = await service.RefundOrderAsync(
            "buyer@example.com",
            orderId,
            new RefundOrderRequest { Amount = 10m, IdempotencyKey = "refund-key-1" },
            null,
            false,
            CancellationToken.None);

        Assert.AreEqual("REF1", result.PayPalRefundId);
        Assert.AreEqual(10m, result.Amount);
        Assert.AreEqual(10m, result.TotalRefunded);
    }

    [TestMethod]
    public async Task Cancel_SettlesVoid_WhenVoidConnectionDrops()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/void", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v2/payments/authorizations/AUTH1")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "AUTH1",
                  "status": "VOIDED",
                  "amount": { "currency_code": "USD", "value": "39.00" }
                }
                """);
            }
            return null;
        });

        var (service, _, _, orderId) = await CreateAuthorizedOrderAsync(handler);
        var result = await service.CancelOrderAsync(orderId, CancellationToken.None);

        Assert.AreEqual("Voided", result.PaymentStatus);
        Assert.AreEqual("Cancelled", result.Status);
    }

    [TestMethod]
    public async Task SavePaymentMethod_SettlesToken_WhenVaultConnectionDrops()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v3/vault/payment-tokens")
            {
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v3/vault/payment-tokens")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "total_items": 1,
                  "total_pages": 1,
                  "payment_tokens": [{
                    "id": "TOKEN1",
                    "payment_source": {
                      "card": {
                        "last_digits": "1111",
                        "brand": "VISA",
                        "expiry": "2030-12"
                      }
                    }
                  }]
                }
                """);
            }
            return null;
        });

        var db = CreateDb();
        var service = CreateService(db, handler);
        var result = await service.SavePaymentMethodAsync(
            "buyer@example.com",
            new SavePaymentMethodRequest
            {
                Card = new CardDetailsRequest
                {
                    Name = "Test Shopper",
                    Number = "4111111111111111",
                    Expiry = "2030-12",
                    SecurityCode = "123"
                }
            },
            CancellationToken.None);

        Assert.IsTrue(result.PaymentMethodId > 0);
        Assert.AreEqual("1111", result.Last4);
        Assert.AreEqual("VISA", result.Brand);
    }

    [TestMethod]
    public async Task DeletePaymentMethod_SettlesDeletion_WhenVaultConnectionDrops()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete && path == "/v3/vault/payment-tokens/TOKEN1")
            {
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v3/vault/payment-tokens/TOKEN1")
            {
                return Json(HttpStatusCode.NotFound, """
                { "name": "RESOURCE_NOT_FOUND", "message": "not found", "debug_id": "mock" }
                """);
            }
            return null;
        });

        var db = CreateDb();
        var entity = new PaymentMethod("buyer@example.com", "TOKEN1", "1111", "VISA", "2030-12", "VISA ending 1111");
        db.PaymentMethods.Add(entity);
        await db.SaveChangesAsync();
        var service = CreateService(db, handler);

        var result = await service.DeletePaymentMethodAsync("buyer@example.com", entity.Id, CancellationToken.None);

        Assert.AreEqual(entity.Id, result.PaymentMethodId);
        Assert.AreEqual(0, await db.PaymentMethods.CountAsync());
    }

    [TestMethod]
    public async Task Fulfil_SettlesRenewal_WhenReauthorizeConnectionDrops()
    {
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/reauthorize", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }
            if (request.Method == HttpMethod.Get && path == "/v2/payments/authorizations/AUTH1")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "AUTH2",
                  "status": "CREATED",
                  "expiration_time": "2099-01-01T00:00:00Z"
                }
                """);
            }
            if (request.Method == HttpMethod.Post && path == "/v2/payments/authorizations/AUTH2/capture")
            {
                return Json(HttpStatusCode.OK, """
                {
                  "id": "CAP1",
                  "status": "COMPLETED",
                  "amount": { "currency_code": "USD", "value": "39.00" },
                  "seller_receivable_breakdown": {
                    "gross_amount": { "currency_code": "USD", "value": "39.00" },
                    "paypal_fee": { "currency_code": "USD", "value": "1.50" },
                    "net_amount": { "currency_code": "USD", "value": "37.50" }
                  }
                }
                """);
            }
            return null;
        });

        var (service, _, _, orderId) = await CreateAuthorizedOrderAsync(handler, order =>
        {
            order.MarkAuthorized("MOCKORDER", "AUTH1", "CREATED", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);
        });

        var result = await service.FulfilOrderAsync(orderId, CancellationToken.None);

        Assert.AreEqual("Captured", result.PaymentStatus);
        Assert.AreEqual("AUTH2", result.PayPalAuthorizationId);
        Assert.IsTrue(result.Reauthorized);
    }

    [TestMethod]
    public async Task Pay_RetriesCreateOrder_WhenCreateOrderConnectionDrops()
    {
        var createAttempts = 0;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v2/checkout/orders")
            {
                if (Interlocked.Increment(ref createAttempts) == 1)
                {
                    throw new HttpRequestException("connection reset");
                }
                return Json(HttpStatusCode.OK, """
                {
                  "id": "MOCKORDER",
                  "status": "COMPLETED",
                  "purchase_units": [{
                    "payments": {
                      "authorizations": [{
                        "id": "AUTH1",
                        "status": "CREATED",
                        "expiration_time": "2099-01-01T00:00:00Z"
                      }]
                    }
                  }]
                }
                """);
            }
            return null;
        });

        var db = CreateDb();
        db.CatalogItems.Add(new CatalogItem(1, 1, "desc", "item", 19.5m, "pic"));
        await db.SaveChangesAsync();
        var service = CreateService(db, handler);
        var created = await service.CreateOrderAsync(
            "buyer@example.com",
            new CreateOrderRequest { Items = [new OrderItemRequestDto { CatalogItemId = 1, Quantity = 2 }] },
            CancellationToken.None);

        var result = await service.PayOrderAsync(
            "buyer@example.com",
            created.OrderId,
            new PayOrderRequest
            {
                Card = new CardDetailsRequest
                {
                    Name = "Test Shopper",
                    Number = "4111111111111111",
                    Expiry = "2030-12",
                    SecurityCode = "123"
                }
            },
            CancellationToken.None);

        Assert.AreEqual("Authorized", result.PaymentStatus);
        Assert.AreEqual(2, createAttempts);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage?> _responder;

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage?> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Json(HttpStatusCode.OK, """{ "access_token": "mock-token", "token_type": "Bearer", "expires_in": 3600 }""");
            }

            var response = _responder(request, body);
            if (response is null)
            {
                return Json(HttpStatusCode.NotFound, """{ "name": "NOT_FOUND", "message": "not found", "debug_id": "mock" }""");
            }
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class FakeUriComposer : IUriComposer
    {
        public string ComposePicUri(string uriTemplate) => uriTemplate;
    }
}
