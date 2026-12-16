using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(
        int orderId,
        string currency,
        decimal amount,
        string idempotencyKey,
        string? reason,
        string payPalRefundId,
        string status,
        decimal? payPalFee,
        decimal? netAmount,
        decimal? totalRefundedAmount)
    {
        OrderId = orderId;
        Currency = currency;
        Amount = amount;
        IdempotencyKey = idempotencyKey;
        Reason = reason;
        PayPalRefundId = payPalRefundId;
        Status = status;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        TotalRefundedAmount = totalRefundedAmount;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string? Reason { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string Status { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal? TotalRefundedAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
