using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(int paymentId, string idempotencyKey, string paypalRefundId, decimal amount,
        string currency, string status, string? note, System.DateTimeOffset createdAt)
    {
        Guard.Against.NullOrEmpty(idempotencyKey, nameof(idempotencyKey));
        Guard.Against.NullOrEmpty(paypalRefundId, nameof(paypalRefundId));
        Guard.Against.NegativeOrZero(amount, nameof(amount));

        PaymentId = paymentId;
        IdempotencyKey = idempotencyKey;
        PayPalRefundId = paypalRefundId;
        Amount = amount;
        Currency = currency;
        Status = status;
        Note = note;
        CreatedAt = createdAt;
    }

    public int PaymentId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string PayPalRefundId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public string? Note { get; private set; }
    public System.DateTimeOffset CreatedAt { get; private set; }
}
