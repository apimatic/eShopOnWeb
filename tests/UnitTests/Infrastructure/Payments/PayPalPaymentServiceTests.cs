using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Payments;

public class PayPalPaymentServiceTests
{
    private const string TokenJson =
        """{"access_token":"test-token","token_type":"Bearer","expires_in":3600}""";

    private const string RenewedAuthorizationJson =
        """{"id":"AUTH2","status":"CREATED","expiration_time":"2027-01-01T00:00:00Z"}""";

    private const string CaptureJson =
        """{"id":"CAP1","status":"COMPLETED","amount":{"currency_code":"USD","value":"19.50"},"seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"19.50"},"paypal_fee":{"currency_code":"USD","value":"1.00"},"net_amount":{"currency_code":"USD","value":"18.50"}}}""";

    private const string ExpiredAuthorizationJson =
        """{"name":"UNPROCESSABLE_ENTITY","message":"The authorization has expired.","debug_id":"debug-1","details":[{"issue":"AUTHORIZATION_EXPIRED"}]}""";

    private const string OrderWithCaptureJson =
        """{"id":"PAYPAL-ORDER-1","status":"COMPLETED","purchase_units":[{"payments":{"captures":[{"id":"CAP-RECOVERED","status":"COMPLETED","amount":{"currency_code":"USD","value":"19.50"},"seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"19.50"},"paypal_fee":{"currency_code":"USD","value":"1.00"},"net_amount":{"currency_code":"USD","value":"18.50"}}}]}}]}""";

    private const string RefundJson =
        """{"id":"REF1","status":"COMPLETED","amount":{"currency_code":"USD","value":"5.00"}}""";

    private const string NotFoundJson =
        """{"name":"RESOURCE_NOT_FOUND","message":"The token was not found.","debug_id":"debug-2"}""";

    [Fact]
    public async Task FulfilRenewsExpiredAuthorizationThenCaptures()
    {
        var database = new InMemoryDatabaseRoot();
        await using var context = CreateContext(database);
        var order = await SeedAuthorizedOrderAsync(context, DateTimeOffset.UtcNow.AddDays(-1));

        var handler = new PayPalStubHandler { FailFirstCapture = true };
        var service = CreateService(context, handler);

        var result = await service.FulfilAsync(order.Id);

        Assert.Equal(nameof(PaymentStatus.Captured), result.Status);
        Assert.Equal("CAP1", result.CaptureId);
        Assert.Equal("AUTH2", result.AuthorizationId);
        Assert.Equal(19.50m, result.CapturedAmount);
        Assert.Equal(1.00m, result.PayPalFee);
        Assert.Equal(18.50m, result.NetAmount);
        Assert.Contains(handler.Calls, call => call.Contains("/reauthorize", StringComparison.Ordinal));
        Assert.Equal(2, handler.Calls.Count(call => call.Contains("/capture", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ConcurrentFulfilCallsCaptureOnlyOnce()
    {
        var database = new InMemoryDatabaseRoot();
        await using var firstContext = CreateContext(database);
        var order = await SeedAuthorizedOrderAsync(firstContext, DateTimeOffset.UtcNow.AddDays(7));

        var handler = new PayPalStubHandler
        {
            CaptureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        var firstService = CreateService(firstContext, handler);
        var firstCall = firstService.FulfilAsync(order.Id);

        await handler.CaptureStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using var secondContext = CreateContext(database);
        var secondService = CreateService(secondContext, handler);

        var conflict = await Assert.ThrowsAsync<PaymentConflictException>(() => secondService.FulfilAsync(order.Id));
        Assert.Contains("already in progress", conflict.Message, StringComparison.OrdinalIgnoreCase);

        handler.CaptureGate.SetResult();
        var result = await firstCall;

        Assert.Equal(nameof(PaymentStatus.Captured), result.Status);
        Assert.Equal(1, handler.Calls.Count(call => call.Contains("/capture", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CaptureConnectionFailureSettlesViaGetOrder()
    {
        var database = new InMemoryDatabaseRoot();
        await using var context = CreateContext(database);
        var order = await SeedAuthorizedOrderAsync(context, DateTimeOffset.UtcNow.AddDays(7));

        var handler = new PayPalStubHandler { FailCaptureConnection = true };
        var service = CreateService(context, handler);

        var result = await service.FulfilAsync(order.Id);

        Assert.Equal(nameof(PaymentStatus.Captured), result.Status);
        Assert.Equal("CAP-RECOVERED", result.CaptureId);
        Assert.Equal(19.50m, result.CapturedAmount);
        Assert.Equal(1.00m, result.PayPalFee);
        Assert.Equal(18.50m, result.NetAmount);
        Assert.Contains(handler.Calls, call => call.Contains("/v2/checkout/orders/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefundConnectionFailureMarksUnknownAndRetrySettles()
    {
        var database = new InMemoryDatabaseRoot();
        await using var context = CreateContext(database);
        var order = await SeedCapturedOrderAsync(context);

        var handler = new PayPalStubHandler { FailFirstRefundConnection = true };
        var service = CreateService(context, handler);

        var first = await Assert.ThrowsAsync<PaymentProviderException>(
            () => service.RefundAsync(order.Id, new RefundInput("refund-key-1", 5.00m)));
        Assert.Equal(HttpStatusCode.BadGateway, first.StatusCode);

        var result = await service.RefundAsync(order.Id, new RefundInput("refund-key-1", 5.00m));

        Assert.Equal("REF1", result.PayPalRefundId);
        Assert.Equal("COMPLETED", result.Status);
        Assert.Equal(5.00m, result.Amount);
        Assert.Single(context.PaymentRefunds.Where(r => r.OrderPaymentId == order.Id && r.IdempotencyKey == "refund-key-1"));
    }

    [Fact]
    public async Task DeleteConnectionFailureTreatsMissingTokenAsDeleted()
    {
        var database = new InMemoryDatabaseRoot();
        await using var context = CreateContext(database);
        var saved = new SavedPaymentMethod("buyer@example.com", "TOKEN1", "VISA", "1111", "2030-12", "Test User");
        context.SavedPaymentMethods.Add(saved);
        await context.SaveChangesAsync();

        var handler = new PayPalStubHandler { FailDeleteConnection = true };
        var service = CreateService(context, handler);

        await service.DeleteCardAsync("buyer@example.com", saved.Id);

        Assert.Empty(context.SavedPaymentMethods.Where(card => card.Id == saved.Id));
    }

    private static async Task<Order> SeedAuthorizedOrderAsync(CatalogContext context, DateTimeOffset expiresAt)
    {
        var order = new Order(
            "buyer@example.com",
            new Address("1 Test St", "Testville", "CA", "USA", "90210"),
            new List<OrderItem>
            {
                new(new CatalogItemOrdered(1, "Test item", "item.png"), 19.50m, 1)
            });

        context.Orders.Add(order);
        await context.SaveChangesAsync();

        var payment = new OrderPayment(order.Id, order.BuyerId, order.Total(), "USD");
        payment.MarkAuthorized("PAYPAL-ORDER-1", "AUTH1", "CREATED", expiresAt);
        context.OrderPayments.Add(payment);
        await context.SaveChangesAsync();

        return order;
    }

    private static async Task<Order> SeedCapturedOrderAsync(CatalogContext context)
    {
        var order = await SeedAuthorizedOrderAsync(context, DateTimeOffset.UtcNow.AddDays(7));
        var payment = await context.OrderPayments.FirstAsync(p => p.OrderId == order.Id);
        payment.MarkCaptured("CAP1", "COMPLETED", 19.50m, 1.00m, 18.50m);
        await context.SaveChangesAsync();
        return order;
    }

    private static CatalogContext CreateContext(InMemoryDatabaseRoot root)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("paypal-payment-tests", root)
            .Options;
        return new CatalogContext(options);
    }

    private static PayPalPaymentService CreateService(CatalogContext context, HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var clientOptions = new PayPalServerSdkClientOptions
        {
            Environment = ServerEnvironment.Sandbox,
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-id", ClientSecret = "test-secret" },
            Timeout = TimeSpan.FromSeconds(10),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };

        var client = new PayPalServerSdkClient(httpClient, clientOptions);
        var payPalOptions = Options.Create(new PayPalOptions
        {
            ClientId = "test-id",
            ClientSecret = "test-secret",
            Environment = "sandbox",
            Currency = "USD"
        });

        return new PayPalPaymentService(
            context,
            client,
            payPalOptions,
            NullLogger<PayPalPaymentService>.Instance,
            TimeProvider.System);
    }

    private sealed class PayPalStubHandler : HttpMessageHandler
    {
        private int _captureAttempts;
        private int _refundAttempts;

        public List<string> Calls { get; } = new();
        public TaskCompletionSource CaptureStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? CaptureGate { get; init; }
        public bool FailFirstCapture { get; init; }
        public bool FailCaptureConnection { get; init; }
        public bool FailFirstRefundConnection { get; init; }
        public bool FailDeleteConnection { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add($"{request.Method} {path}");

            if (path.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, TokenJson, request);
            }

            if (path.Contains("/reauthorize", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, RenewedAuthorizationJson, request);
            }

            if (path.Contains("/refund", StringComparison.Ordinal))
            {
                var refundAttempt = Interlocked.Increment(ref _refundAttempts);
                if (refundAttempt == 1 && FailFirstRefundConnection)
                {
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.OK, RefundJson, request);
            }

            if (path.Contains("/capture", StringComparison.Ordinal))
            {
                if (FailCaptureConnection)
                {
                    throw new HttpRequestException("connection reset");
                }

                var attempt = Interlocked.Increment(ref _captureAttempts);
                if (attempt == 1 && CaptureGate is not null)
                {
                    CaptureStarted.TrySetResult();
                    await CaptureGate.Task.WaitAsync(cancellationToken);
                }

                if (attempt == 1 && FailFirstCapture)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, ExpiredAuthorizationJson, request);
                }

                return Json(HttpStatusCode.OK, CaptureJson, request);
            }

            if (path.Contains("/v3/vault/payment-tokens/", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Delete)
                {
                    if (FailDeleteConnection)
                    {
                        throw new HttpRequestException("connection reset");
                    }

                    return new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
                }

                return Json(HttpStatusCode.NotFound, NotFoundJson, request);
            }

            if (request.Method == HttpMethod.Get && path.Contains("/v2/checkout/orders/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, OrderWithCaptureJson, request);
            }

            return Json(HttpStatusCode.NotFound, "{}", request);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body, HttpRequestMessage request) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
    }
}

