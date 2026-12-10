using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A durable claim taken before a PayPal write. The primary key is the deterministic
/// operation key, so the store itself refuses a second concurrent request for the same
/// operation before it can reach PayPal.
/// </summary>
public class PaymentClaim : IAggregateRoot
{
#pragma warning disable CS8618 // Required by Entity Framework
    private PaymentClaim() { }
#pragma warning restore CS8618

    public PaymentClaim(string key, string operation, int orderId)
    {
        Key = key;
        Operation = operation;
        OrderId = orderId;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string Key { get; private set; }
    public string Operation { get; private set; }
    public int OrderId { get; private set; }
    public string? ResultJson { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public void Complete(string resultJson)
    {
        ResultJson = resultJson;
        CompletedAt = DateTimeOffset.UtcNow;
    }
}
