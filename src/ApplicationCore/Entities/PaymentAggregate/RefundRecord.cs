using System;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class RefundRecord : BaseEntity, IAggregateRoot
{
#pragma warning disable CS8618
    private RefundRecord() { }
#pragma warning restore CS8618

    public RefundRecord(int orderId, string idempotencyKey, decimal amount, string currency)
    {
        OrderId = orderId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = "PENDING";
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int OrderId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string? PayPalRefundId { get; private set; }
    public string? Status { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void SetPayPalResult(string refundId, string? status)
    {
        PayPalRefundId = refundId;
        Status = status ?? "COMPLETED";
        Touch();
    }

    public void SetStatus(string status)
    {
        Status = status;
        Touch();
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
