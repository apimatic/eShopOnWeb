using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(int orderId, string paypalRefundId, string idempotencyKey, decimal amount, string currency, string status, string? note = null)
    {
        OrderId = orderId;
        PayPalRefundId = paypalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        Note = note;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public string? Note { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UpdatedAt { get; private set; }

    public void UpdateFromPayPal(string status, decimal? paypalFee, decimal? netAmount)
    {
        Status = status;
        if (paypalFee.HasValue) PayPalFee = paypalFee;
        if (netAmount.HasValue) NetAmount = netAmount;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
