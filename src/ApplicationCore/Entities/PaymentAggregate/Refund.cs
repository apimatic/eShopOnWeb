using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class Refund : BaseEntity, IAggregateRoot
{
    private Refund() { }

    public Refund(
        int paymentId,
        int orderId,
        string payPalRefundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        DateTimeOffset createdAt,
        decimal? paypalFee,
        decimal? netAmount,
        decimal? totalRefundedAmount)
    {
        PaymentId = paymentId;
        OrderId = orderId;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        CreatedAt = createdAt;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        TotalRefundedAmount = totalRefundedAmount;
    }

    public int PaymentId { get; private set; }
    public int OrderId { get; private set; }
    public string PayPalRefundId { get; private set; } = string.Empty;
    public string IdempotencyKey { get; private set; } = string.Empty;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal? TotalRefundedAmount { get; private set; }
}
