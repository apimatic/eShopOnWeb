using System;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.UnitTests.Builders;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Entities.OrderTests;

public class OrderPaymentStatus
{
    [Fact]
    public void NewOrderAwaitsPayment()
    {
        var order = new OrderBuilder().Build();

        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
    }

    [Fact]
    public void FollowsAuthorizeFulfilRefundLifecycle()
    {
        var order = new OrderBuilder().Build();

        order.MarkAuthorized();
        Assert.Equal(OrderStatus.Authorized, order.Status);

        order.MarkFulfilled();
        Assert.Equal(OrderStatus.Fulfilled, order.Status);

        order.MarkRefunded(5m, 10m);
        Assert.Equal(OrderStatus.PartiallyRefunded, order.Status);

        order.MarkRefunded(10m, 10m);
        Assert.Equal(OrderStatus.Refunded, order.Status);
    }

    [Fact]
    public void CannotFulfilBeforeAuthorization()
    {
        var order = new OrderBuilder().Build();

        Assert.Throws<InvalidOperationException>(() => order.MarkFulfilled());
    }

    [Fact]
    public void CannotCancelAfterFulfilment()
    {
        var order = new OrderBuilder().Build();
        order.MarkAuthorized();
        order.MarkFulfilled();

        Assert.Throws<InvalidOperationException>(() => order.MarkCancelled());
    }

    [Fact]
    public void PaymentTracksAuthorizationCaptureAndRefunds()
    {
        var payment = new Payment(1, "buyer", "USD", 10m);
        Assert.Equal(PaymentStatus.Pending, payment.Status);

        payment.RecordAuthorization("PO-1", "AUTH-1", "CREATED", null, null);
        Assert.Equal(PaymentStatus.Authorized, payment.Status);

        payment.RecordCapture("CAP-1", "COMPLETED", 10m, 1m, 9m);
        Assert.Equal(PaymentStatus.Captured, payment.Status);
        Assert.Equal(1m, payment.PayPalFee);
        Assert.Equal(9m, payment.NetAmount);

        payment.RecordRefund(4m);
        Assert.Equal(PaymentStatus.PartiallyRefunded, payment.Status);
        Assert.Equal(4m, payment.RefundedAmount);

        payment.RecordRefund(6m);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal(10m, payment.RefundedAmount);
    }
}
