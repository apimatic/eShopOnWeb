using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Entities;

public class OrderPaymentTests
{
    private static OrderPayment Captured(decimal amount) => new() { CapturedAmount = amount };

    [Fact]
    public void RefundableIsCapturedMinusRefunds_IgnoringFailedOnes()
    {
        var p = Captured(39m);
        p.Refunds.Add(new PaymentRefund { Amount = 10m, Status = "COMPLETED" });
        p.Refunds.Add(new PaymentRefund { Amount = 5m, Status = "PENDING" });
        p.Refunds.Add(new PaymentRefund { Amount = 20m, Status = "FAILED" });

        Assert.Equal(15m, p.RefundedAmount());
        Assert.Equal(24m, p.RefundableAmount());
    }

    [Fact]
    public void RefundableNeverGoesNegative()
    {
        var p = Captured(10m);
        p.Refunds.Add(new PaymentRefund { Amount = 12m, Status = "COMPLETED" });
        Assert.Equal(0m, p.RefundableAmount());
    }

    [Fact]
    public void NothingIsRefundableBeforeCapture() => Assert.Equal(0m, new OrderPayment().RefundableAmount());
}
