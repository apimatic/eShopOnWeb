using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentOperationClaim
{
    public string Id { get; private set; } = string.Empty;
    public string Operation { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; private set; }

    private PaymentOperationClaim() { }

    public PaymentOperationClaim(string id, string operation, string reference)
    {
        Id = id;
        Operation = operation;
        Reference = reference;
    }

    public void Complete()
    {
        CompletedAt = DateTimeOffset.UtcNow;
    }
}
