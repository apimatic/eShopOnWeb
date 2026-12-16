using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentOperation : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentOperation() {}

    public PaymentOperation(string id, string operation, int orderId, string paypalRequestId)
    {
        Id = id;
        Operation = operation;
        OrderId = orderId;
        PayPalRequestId = paypalRequestId;
        Status = "InProgress";
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string Id { get; private set; }
    public string Operation { get; private set; }
    public int OrderId { get; private set; }
    public string PayPalRequestId { get; private set; }
    public string Status { get; private set; }
    public string? ReferenceId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public void Complete(string? referenceId)
    {
        Status = "Completed";
        ReferenceId = referenceId;
        CompletedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = "Unknown";
    }
}
