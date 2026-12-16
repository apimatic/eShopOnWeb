using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(int orderPaymentId, string payPalRefundId, string idempotencyKey, decimal amount, string currency, string status, decimal? payPalFee = null, DateTimeOffset? createdAt = null)
    {
        OrderPaymentId = orderPaymentId;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        PayPalFee = payPalFee;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
    }

    public int OrderPaymentId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
