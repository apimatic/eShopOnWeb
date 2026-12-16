using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.Payments;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class PayPalPaymentServiceTests
{
    private const string TokenJson = """{"access_token":"test-token","token_type":"Bearer","expires_in":3600}""";

    [Fact]
    public async Task Fulfil_Renews_Stale_Authorization_Then_Captures()
    {
        using var db = CreateContext();
        var order = await SeedOrderAsync(db, 12m);
        db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = PaymentStatuses.Authorized,
            Amount = 12m,
            Currency = "USD",
            PayPalOrderId = "ORDER1",
            PayPalOrderStatus = "COMPLETED",
            AuthorizationId = "AUTH1",
            AuthorizationStatus = "CREATED",
            AuthorizationExpiresAt = DateTimeOffset.UtcNow.AddDays(-1),
            InvoiceId = "ES-1-test"
        });
        await db.SaveChangesAsync();

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/oauth2/token")
                return StubHandler.Json(TokenJson);
            if (path == "/v2/payments/authorizations/AUTH1/reauthorize")
                return StubHandler.Json("""{"id":"AUTH2","status":"CREATED","amount":{"currency_code":"USD","value":"12.00"},"expiration_time":"2030-01-01T00:00:00Z"}""");
            if (path == "/v2/payments/authorizations/AUTH2/capture")
                return StubHandler.Json(CapturedPaymentJson("CAP1", "12.00", "0.80", "11.20"));
            throw new InvalidOperationException($"Unexpected PayPal call: {request.Method} {path}");
        });

        var service = CreateService(db, handler);
        var result = await service.FulfilOrderAsync(order.Id);

        Assert.Equal(PaymentStatuses.Captured, result.Status);
        Assert.Equal("AUTH2", result.Payment!.AuthorizationId);
        Assert.Equal("CAP1", result.Payment.CaptureId);
        Assert.Equal(0.80m, result.Payment.FeeAmount);
        Assert.Equal(11.20m, result.Payment.NetAmount);
        Assert.Contains("/v2/payments/authorizations/AUTH1/reauthorize", handler.Paths);
        Assert.Contains("/v2/payments/authorizations/AUTH2/capture", handler.Paths);
    }

    [Fact]
    public async Task Fulfil_UnknownCaptureOutcome_SettlesViaProviderState()
    {
        using var db = CreateContext();
        var order = await SeedOrderAsync(db, 12m);
        db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = PaymentStatuses.Authorized,
            Amount = 12m,
            Currency = "USD",
            PayPalOrderId = "ORDER1",
            PayPalOrderStatus = "COMPLETED",
            AuthorizationId = "AUTH1",
            AuthorizationStatus = "CREATED",
            AuthorizationExpiresAt = DateTimeOffset.UtcNow.AddDays(10),
            InvoiceId = "ES-1-test"
        });
        await db.SaveChangesAsync();

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/oauth2/token")
                return StubHandler.Json(TokenJson);
            if (path == "/v2/payments/authorizations/AUTH1/capture")
                throw new HttpRequestException("connection reset after send");
            if (path == "/v2/payments/authorizations/AUTH1" && request.Method == HttpMethod.Get)
                return StubHandler.Json("""{"id":"AUTH1","status":"CAPTURED","amount":{"currency_code":"USD","value":"12.00"}}""");
            if (path == "/v2/checkout/orders/ORDER1" && request.Method == HttpMethod.Get)
                return StubHandler.Json("""
                    {
                      "id": "ORDER1",
                      "status": "COMPLETED",
                      "purchase_units": [
                        {
                          "payments": {
                            "captures": [
                              {
                                "id": "CAP1",
                                "status": "COMPLETED",
                                "amount": { "currency_code": "USD", "value": "12.00" },
                                "seller_receivable_breakdown": {
                                  "gross_amount": { "currency_code": "USD", "value": "12.00" },
                                  "paypal_fee": { "currency_code": "USD", "value": "0.80" },
                                  "net_amount": { "currency_code": "USD", "value": "11.20" }
                                }
                              }
                            ]
                          }
                        }
                      ]
                    }
                    """);
            throw new InvalidOperationException($"Unexpected PayPal call: {request.Method} {path}");
        });

        var service = CreateService(db, handler);
        var result = await service.FulfilOrderAsync(order.Id);

        Assert.Equal(PaymentStatuses.Captured, result.Status);
        Assert.Equal("CAP1", result.Payment!.CaptureId);
        Assert.Equal(0.80m, result.Payment.FeeAmount);
        Assert.Equal(11.20m, result.Payment.NetAmount);
        Assert.Contains("/v2/payments/authorizations/AUTH1", handler.Paths);
        Assert.Contains("/v2/checkout/orders/ORDER1", handler.Paths);
    }

    [Fact]
    public async Task Refund_RepeatedKey_DoesNotRefundTwice_AndDistinctKeysRemainAllowed()
    {
        using var db = CreateContext();
        var order = await SeedOrderAsync(db, 12m);
        db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = PaymentStatuses.Captured,
            Amount = 12m,
            Currency = "USD",
            PayPalOrderId = "ORDER1",
            AuthorizationId = "AUTH1",
            CaptureId = "CAP1",
            CaptureStatus = "COMPLETED",
            CapturedAmount = 12m,
            InvoiceId = "ES-1-test"
        });
        await db.SaveChangesAsync();

        var refundCount = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/oauth2/token")
                return StubHandler.Json(TokenJson);
            if (path == "/v2/payments/captures/CAP1/refund")
            {
                refundCount++;
                var amount = refundCount == 1 ? "5.00" : "3.00";
                return StubHandler.Json("{\"id\":\"REF" + refundCount + "\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"" + amount + "\"}}");
            }
            throw new InvalidOperationException($"Unexpected PayPal call: {request.Method} {path}");
        });

        var service = CreateService(db, handler);
        var first = await service.RefundOrderAsync(order.Id, order.BuyerId, false, 5m, "key-1");
        var repeat = await service.RefundOrderAsync(order.Id, order.BuyerId, false, 5m, "key-1");
        var second = await service.RefundOrderAsync(order.Id, order.BuyerId, false, 3m, "key-2");

        Assert.Equal("REF1", first.RefundId);
        Assert.Equal("REF1", repeat.RefundId);
        Assert.Equal("REF2", second.RefundId);
        Assert.Equal(2, refundCount);
        Assert.Equal(8m, second.RefundedTotal);
        Assert.Equal(4m, second.RemainingRefundableAmount);

        var ex = await Assert.ThrowsAsync<PaymentOperationException>(
            () => service.RefundOrderAsync(order.Id, order.BuyerId, false, 5m, "key-3"));
        Assert.Equal(422, ex.StatusCode);
        Assert.Equal(2, refundCount);
    }

    [Fact]
    public async Task Shopper_Cannot_Read_Or_Use_Another_Shoppers_Order()
    {
        using var db = CreateContext();
        var order = await SeedOrderAsync(db, 12m);
        var handler = new StubHandler(_ => throw new InvalidOperationException("PayPal must not be called"));
        var service = CreateService(db, handler);

        var ex = await Assert.ThrowsAsync<PaymentOperationException>(
            () => service.PayOrderAsync("other@test.com", order.Id, new PayOrderCommand
            {
                Card = new CardDetails { Name = "Other", Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "123" }
            }));
        Assert.Equal(404, ex.StatusCode);
        Assert.Empty(handler.Requests);
    }

    private static CatalogContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static async Task<Order> SeedOrderAsync(CatalogContext db, decimal price)
    {
        var order = new Order(
            "buyer@test.com",
            new Address("1 Main St", "Kent", "OH", "United States", "44240"),
            new List<OrderItem>
            {
                new(new CatalogItemOrdered(1, "Test Item", "pic.png"), price, 1)
            });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order;
    }

    private static PayPalPaymentService CreateService(CatalogContext db, StubHandler handler)
    {
        var options = new PayPalOptions
        {
            ClientId = "test-id",
            ClientSecret = "test-secret",
            Environment = "sandbox",
            Currency = "USD"
        };
        var client = new PayPalServerSdkClient(
            new HttpClient(handler),
            new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = options.ClientId, ClientSecret = options.ClientSecret },
                Environment = ServerEnvironment.Sandbox,
                Retry = RetryOptions.Disabled(),
                Timeout = TimeSpan.FromSeconds(5),
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
            });
        return new PayPalPaymentService(db, client, Options.Create(options), NullLogger<PayPalPaymentService>.Instance);
    }

    private static string CapturedPaymentJson(string id, string gross, string fee, string net) => $$"""
        {
          "id": "{{id}}",
          "status": "COMPLETED",
          "amount": { "currency_code": "USD", "value": "{{gross}}" },
          "seller_receivable_breakdown": {
            "gross_amount": { "currency_code": "USD", "value": "{{gross}}" },
            "paypal_fee": { "currency_code": "USD", "value": "{{fee}}" },
            "net_amount": { "currency_code": "USD", "value": "{{net}}" }
          }
        }
        """;

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Paths => Requests.Select(r => r.RequestUri!.AbsolutePath).ToList();

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
