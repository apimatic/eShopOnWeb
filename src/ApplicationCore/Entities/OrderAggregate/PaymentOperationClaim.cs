using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentOperationClaim
{
    private PaymentOperationClaim()
    {
        Operation = string.Empty;
        RequestId = string.Empty;
        Status = "InProgress";
    }

    public PaymentOperationClaim(int orderId, string operation, string requestId)
    {
        OrderId = orderId;
        Operation = operation;
        RequestId = requestId;
        Status = "InProgress";
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string Operation { get; private set; }
    public string RequestId { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

    public void MarkCompleted()
    {
        Status = "Completed";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = "Unknown";
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
