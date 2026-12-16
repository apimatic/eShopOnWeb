using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618
    private PaymentRefund() { }
    #pragma warning restore CS8618

    public PaymentRefund(int paymentId, int orderId, string buyerId, string idempotencyKey, string currency, decimal amount, string? payPalRefundId, string status)
    {
        PaymentId = paymentId;
        OrderId = orderId;
        BuyerId = buyerId;
        IdempotencyKey = idempotencyKey;
        Currency = currency;
        Amount = amount;
        PayPalRefundId = payPalRefundId;
        Status = status;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int PaymentId { get; private set; }
    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string? PayPalRefundId { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
