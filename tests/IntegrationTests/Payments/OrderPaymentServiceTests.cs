using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class OrderPaymentServiceTests
{
    private static CatalogContext NewContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static OrderPaymentService NewService(CatalogContext context, IPaymentGateway gateway) =>
        new(
            context,
            gateway,
            Options.Create(new PayPalSettings
            {
                ClientId = "test-client",
                ClientSecret = "test-secret",
                Environment = "sandbox",
                Currency = "USD"
            }),
            NullLogger<OrderPaymentService>.Instance);

    private static Order NewAuthorizedOrder(CatalogContext context, DateTimeOffset? expiresAt = null)
    {
        var order = new Order(
            "shopper@example.com",
            new Address("1 Main St", "San Jose", "CA", "US", "95131"),
            new List<OrderItem>
            {
                new(new CatalogItemOrdered(1, "Item", "pic.png"), 10m, 1)
            });
        order.SetCurrency("USD");
        order.RecordAuthorization(
            "PAYPALORDER1",
            "AUTH1",
            "CREATED",
            expiresAt ?? DateTimeOffset.UtcNow.AddDays(1),
            "VISA ending 1111");
        context.Orders.Add(order);
        context.SaveChanges();
        return order;
    }

    [Fact]
    public async Task Fulfil_RenewsStaleAuthorizationBeforeCapturing()
    {
        using var context = NewContext();
        var order = NewAuthorizedOrder(context, DateTimeOffset.UtcNow.AddDays(-1));
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult("AUTH1", "CREATED", DateTimeOffset.UtcNow.AddDays(-1).ToString("O"), "USD", "10.00"));
        gateway.ReauthorizeAsync("AUTH1", 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult("AUTH2", "CREATED", DateTimeOffset.UtcNow.AddDays(1).ToString("O"), "USD", "10.00"));
        gateway.CaptureAuthorizationAsync("AUTH2", 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalCaptureResult("CAP1", "COMPLETED", "USD", "10.00", "0.50", "9.50"));

        var service = NewService(context, gateway);
        var fulfilled = await service.FulfilOrderAsync(order.Id);

        Assert.Equal(OrderPaymentStatus.Fulfilled, fulfilled.PaymentStatus);
        Assert.Equal("AUTH2", fulfilled.PayPalAuthorizationId);
        Assert.Equal("CAP1", fulfilled.CapturedPaymentId);
        Assert.Equal(10m, fulfilled.CapturedAmount);
        Assert.Equal(0.50m, fulfilled.PayPalFee);
        Assert.Equal(9.50m, fulfilled.NetAmount);
        await gateway.Received(1).ReauthorizeAsync("AUTH1", 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
        await gateway.Received(1).CaptureAuthorizationAsync("AUTH2", 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fulfil_UnrenewableStaleAuthorization_ReturnsActionableConflict()
    {
        using var context = NewContext();
        var order = NewAuthorizedOrder(context, DateTimeOffset.UtcNow.AddDays(-2));
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult("AUTH1", "CREATED", DateTimeOffset.UtcNow.AddDays(-2).ToString("O"), "USD", "10.00"));
        gateway.ReauthorizeAsync("AUTH1", 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<PayPalAuthorizationResult>>(_ => throw new PaymentProviderException(
                422,
                "Authorization expired beyond the reauthorization window.",
                "UNPROCESSABLE_ENTITY",
                422,
                "debug-1",
                false,
                new[] { "AUTHORIZATION_EXPIRED" }));

        var service = NewService(context, gateway);
        var ex = await Assert.ThrowsAsync<PaymentException>(() => service.FulfilOrderAsync(order.Id));

        Assert.Equal(409, ex.StatusCode);
        Assert.Contains("new payment authorization", ex.Message, StringComparison.OrdinalIgnoreCase);
        await gateway.DidNotReceive().CaptureAuthorizationAsync(
            Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fulfil_UnknownCaptureOutcome_SettlesFromPayPalOrderState()
    {
        using var context = NewContext();
        var order = NewAuthorizedOrder(context);
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult("AUTH1", "CREATED", DateTimeOffset.UtcNow.AddDays(1).ToString("O"), "USD", "10.00"));
        gateway.CaptureAuthorizationAsync("AUTH1", 10m, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<PayPalCaptureResult>>(_ => throw new PaymentProviderException(
                502,
                "PayPal did not respond; the operation outcome is unknown.",
                "provider_unreachable",
                outcomeUnknown: true));
        gateway.GetOrderAsync("PAYPALORDER1", Arg.Any<CancellationToken>())
            .Returns(new PayPalOrderResult(
                "PAYPALORDER1",
                "COMPLETED",
                false,
                "AUTH1",
                "CAPTURED",
                null,
                "USD",
                "CAP1",
                "COMPLETED",
                "USD",
                "10.00",
                "0.50",
                "9.50"));

        var service = NewService(context, gateway);
        var fulfilled = await service.FulfilOrderAsync(order.Id);

        Assert.Equal(OrderPaymentStatus.Fulfilled, fulfilled.PaymentStatus);
        Assert.Equal("CAP1", fulfilled.CapturedPaymentId);
        Assert.Equal(0.50m, fulfilled.PayPalFee);
        Assert.Equal(9.50m, fulfilled.NetAmount);
    }

    [Fact]
    public async Task Cancel_UnknownVoidOutcome_SettlesFromAuthorizationState()
    {
        using var context = NewContext();
        var order = NewAuthorizedOrder(context);
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.VoidAuthorizationAsync("AUTH1", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<PayPalAuthorizationResult>>(_ => throw new PaymentProviderException(
                502,
                "PayPal did not respond; the operation outcome is unknown.",
                "provider_unreachable",
                outcomeUnknown: true));
        gateway.GetAuthorizationAsync("AUTH1", Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult("AUTH1", "VOIDED", null, "USD", "10.00"));

        var service = NewService(context, gateway);
        var cancelled = await service.CancelOrderAsync(order.Id);

        Assert.Equal(OrderPaymentStatus.Cancelled, cancelled.PaymentStatus);
        Assert.Equal("VOIDED", cancelled.AuthorizationStatus);
    }

    [Fact]
    public async Task Refund_UnknownOutcome_StaysUnknownOnRepeat()
    {
        using var context = NewContext();
        var order = NewAuthorizedOrder(context);
        order.RecordCapture("CAP1", "COMPLETED", 10m, 0.50m, 9.50m, "USD");
        context.SaveChanges();
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.RefundCaptureAsync("CAP1", 5m, "USD", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<PayPalRefundResult>>(_ => throw new PaymentProviderException(
                502,
                "PayPal did not respond; the operation outcome is unknown.",
                "provider_unreachable",
                outcomeUnknown: true));

        var service = NewService(context, gateway);
        var first = await Assert.ThrowsAsync<PaymentException>(() => service.RefundOrderAsync(order.Id, "shopper@example.com", "key-1", 5m));
        Assert.Equal(502, first.StatusCode);
        Assert.True(first.OutcomeUnknown);

        var second = await Assert.ThrowsAsync<PaymentException>(() => service.RefundOrderAsync(order.Id, "shopper@example.com", "key-1", 5m));
        Assert.Equal(502, second.StatusCode);
        Assert.Equal(2, gateway.ReceivedCalls().Count());
    }

    [Fact]
    public async Task Pay_UnknownClaim_SettlesFromPayPalOrderState()
    {
        using var context = NewContext();
        var order = new Order(
            "shopper@example.com",
            new Address("1 Main St", "San Jose", "CA", "US", "95131"),
            new List<OrderItem>
            {
                new(new CatalogItemOrdered(1, "Item", "pic.png"), 10m, 1)
            });
        order.SetCurrency("USD");
        order.RecordPayPalOrder("PAYPALORDER1");
        context.Orders.Add(order);
        var claim = new PaymentOperationClaim(order.Id, "pay", "request-1");
        claim.MarkUnknown();
        context.PaymentOperationClaims.Add(claim);
        context.SaveChanges();

        var gateway = Substitute.For<IPaymentGateway>();
        gateway.GetOrderAsync("PAYPALORDER1", Arg.Any<CancellationToken>())
            .Returns(new PayPalOrderResult(
                "PAYPALORDER1",
                "COMPLETED",
                false,
                "AUTH1",
                "CREATED",
                DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
                "USD"));

        var service = NewService(context, gateway);
        var card = new CardDetailsInput(
            "Test Shopper",
            "4111111111111111",
            "2030-12",
            "123",
            "VISA",
            new CardBillingAddressInput("1 Main St", null, "San Jose", "CA", "95131", "US"));

        var paid = await service.PayOrderAsync("shopper@example.com", order.Id, new PayOrderInput(card, null));

        Assert.Equal(OrderPaymentStatus.Authorized, paid.PaymentStatus);
        Assert.Equal("AUTH1", paid.PayPalAuthorizationId);
    }
}
