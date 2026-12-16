using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(int PaymentId, int OrderId, string payPalRefundId, string idempotencyKey,
        string requestId, decimal amount, string currency, string status)
    {
        this.PaymentId = PaymentId;
        this.OrderId = OrderId;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        PayPalRequestId = requestId;
        Amount = amount;
        Currency = currency;
        Status = status;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int PaymentId { get; private set; }
    public int OrderId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string PayPalRequestId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
