using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OperationClaim : IAggregateRoot
{
#pragma warning disable CS8618
    private OperationClaim() { }
#pragma warning restore CS8618

    public OperationClaim(string key, string operation, int? orderId = null)
    {
        Key = key;
        Operation = operation;
        OrderId = orderId;
        CreatedAt = DateTimeOffset.UtcNow;
        Status = "InProgress";
    }

    public string Key { get; private set; }
    public string Operation { get; private set; }
    public int? OrderId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public string Status { get; private set; }
    public string? ResultReference { get; private set; }

    public void Complete(string? resultReference = null)
    {
        Status = "Completed";
        CompletedAt = DateTimeOffset.UtcNow;
        ResultReference = resultReference;
    }

    public void MarkUnknown(string? resultReference = null)
    {
        Status = "Unknown";
        ResultReference = resultReference;
    }
}
