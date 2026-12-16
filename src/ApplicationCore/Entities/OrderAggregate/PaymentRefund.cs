using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(int orderId, string payPalRefundId, string idempotencyKey, decimal amount, string currency, string status, string? payPalInvoiceId, string? note, decimal? payPalFee, decimal? netAmount, decimal? totalRefunded)
    {
        OrderId = orderId;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        PayPalInvoiceId = payPalInvoiceId;
        Note = note;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        TotalRefunded = totalRefunded;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public string? PayPalInvoiceId { get; private set; }
    public string? Note { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal? TotalRefunded { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
