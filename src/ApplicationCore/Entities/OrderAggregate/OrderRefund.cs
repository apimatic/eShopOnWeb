using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderRefund : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderRefund() { }

    public OrderRefund(
        int orderId,
        string refundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        decimal? payPalFee,
        decimal? netAmount)
    {
        Guard.Against.NullOrWhiteSpace(refundId, nameof(refundId));
        Guard.Against.NullOrWhiteSpace(idempotencyKey, nameof(idempotencyKey));

        OrderId = orderId;
        RefundId = refundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = string.IsNullOrWhiteSpace(status) ? "COMPLETED" : status;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string RefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
