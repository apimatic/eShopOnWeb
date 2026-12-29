using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.PaymentOrderServiceTests;

public class FulfilAndRefund
{
    private readonly IRepository<Order> _orders = Substitute.For<IRepository<Order>>();
    private readonly IPaymentGateway _gateway = Substitute.For<IPaymentGateway>();
    private readonly PaymentOrderService _service;

    public FulfilAndRefund()
    {
        _gateway.Currency.Returns("USD");
        _service = new PaymentOrderService(_orders, Substitute.For<IReadRepository<CatalogItem>>(),
            Substitute.For<IRepository<SavedCard>>(), _gateway, new KeyedTurns(), Substitute.For<IUriComposer>(),
            Substitute.For<IAppLogger<PaymentOrderService>>());
    }

    private Order AuthorizedOrder(TimeSpan authorizedAgo)
    {
        var item = new OrderItem(new CatalogItemOrdered(1, "Bot", "pic.png"), 10m, 2);
        var order = new Order("shopper", new Address("s", "c", "st", "co", "z"), new List<OrderItem> { item });
        var payment = order.EnsurePayment("USD");
        payment.PayPalOrderId = "PP-ORDER";
        payment.AuthorizationId = "AUTH-1";
        payment.AuthorizationStatus = "CREATED";
        payment.AuthorizedAt = DateTimeOffset.UtcNow - authorizedAgo;
        order.SetStatus(OrderStatus.Authorized);
        _orders.FirstOrDefaultAsync(Arg.Any<OrderWithPaymentByIdSpec>(), Arg.Any<CancellationToken>()).Returns(order);
        return order;
    }

    private static GatewayAuthorization Auth(string id, DateTimeOffset expires) =>
        new(id, "CREATED", 20m, "USD", null, null, expires);

    [Fact]
    public async Task StaleAuthorizationIsRenewedThenCaptured()
    {
        var order = AuthorizedOrder(TimeSpan.FromDays(10));
        _gateway.GetAuthorizationAsync("AUTH-1", Arg.Any<CancellationToken>()).Returns(Auth("AUTH-1", DateTimeOffset.UtcNow.AddDays(-1)));
        _gateway.ReauthorizeAsync("AUTH-1", 20m, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Auth("AUTH-2", DateTimeOffset.UtcNow.AddDays(3)));
        var capture = new GatewayCapture("CAP-1", "COMPLETED", 20m, "USD", 1m, 19m, DateTimeOffset.UtcNow, null);
        _gateway.CaptureAsync("AUTH-2", 20m, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(capture);
        _gateway.GetCaptureAsync("CAP-1", Arg.Any<CancellationToken>()).Returns(capture);

        var result = await _service.FulfilAsync(order.Id, default);

        Assert.Equal(OrderStatus.Fulfilled, result.Status);
        Assert.Equal("CAP-1", result.Payment!.CaptureId);
        Assert.Equal(1m, result.Payment.PayPalFee);
        Assert.Equal(19m, result.Payment.NetAmount);
        await _gateway.Received(1).CaptureAsync("AUTH-2", 20m, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AuthorizationTooOldToRenewSaysSoAndCapturesNothing()
    {
        var order = AuthorizedOrder(TimeSpan.FromDays(40));
        _gateway.GetAuthorizationAsync("AUTH-1", Arg.Any<CancellationToken>()).Returns(Auth("AUTH-1", DateTimeOffset.UtcNow.AddDays(-10)));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _service.FulfilAsync(order.Id, default));

        Assert.Equal(409, ex.StatusCode);
        Assert.Contains("cannot be captured", ex.Message);
        Assert.Contains("AUTH-1", ex.Message);
        await _gateway.DidNotReceive().CaptureAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefusedRenewalIsExplainedToTheOperator()
    {
        var order = AuthorizedOrder(TimeSpan.FromDays(10));
        _gateway.GetAuthorizationAsync("AUTH-1", Arg.Any<CancellationToken>()).Returns(Auth("AUTH-1", DateTimeOffset.UtcNow.AddDays(-1)));
        _gateway.ReauthorizeAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<GatewayAuthorization>>(_ => throw new PaymentGatewayException(GatewayFailureKind.Rejected, "no", 422, "dbg", new[] { "REAUTHORIZATION_NOT_SUPPORTED" }));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _service.FulfilAsync(order.Id, default));

        Assert.Equal(409, ex.StatusCode);
        Assert.Contains("refused to renew", ex.Message);
    }

    [Fact]
    public async Task RefundBeyondWhatWasCapturedIsRejectedWithoutCallingPayPal()
    {
        var order = AuthorizedOrder(TimeSpan.Zero);
        var p = order.Payment!;
        p.CaptureId = "CAP-1";
        p.CapturedAmount = 20m;
        order.SetStatus(OrderStatus.Fulfilled);
        p.AddRefund(new OrderRefund("earlier", 15m) { PayPalRefundId = "R1", Status = "COMPLETED" });

        var ex = await Assert.ThrowsAsync<PaymentException>(() => _service.RefundAsync("shopper", order.Id, "new-key", 6m, default));

        Assert.Equal(422, ex.StatusCode);
        await _gateway.DidNotReceive().RefundAsync(Arg.Any<string>(), Arg.Any<decimal?>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RepeatedRefundKeyReturnsTheExistingRefund()
    {
        var order = AuthorizedOrder(TimeSpan.Zero);
        var p = order.Payment!;
        p.CaptureId = "CAP-1";
        p.CapturedAmount = 20m;
        order.SetStatus(OrderStatus.PartiallyRefunded);
        p.AddRefund(new OrderRefund("k1", 5m) { PayPalRefundId = "R1", Status = "COMPLETED" });

        var (_, refund) = await _service.RefundAsync("shopper", order.Id, "k1", 5m, default);

        Assert.Equal("R1", refund.PayPalRefundId);
        await _gateway.DidNotReceive().RefundAsync(Arg.Any<string>(), Arg.Any<decimal?>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
