using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentOperationClaim
{
    private PaymentOperationClaim() { }

    public PaymentOperationClaim(string key, string operationType, int? orderId)
    {
        Key = key;
        OperationType = operationType;
        OrderId = orderId;
    }

    public string Key { get; private set; } = string.Empty;
    public string OperationType { get; private set; } = string.Empty;
    public int? OrderId { get; private set; }
    public string Status { get; private set; } = "InProgress";
    public string? Message { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; private set; }

    public void Complete()
    {
        Status = "Completed";
        CompletedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown(string message)
    {
        Status = "Unknown";
        Message = message;
    }
}
