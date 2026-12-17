using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentOperationClaim
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentOperationClaim() { }

    public PaymentOperationClaim(string id, string operation, string status, DateTimeOffset createdAt)
    {
        Id = id;
        Operation = operation;
        Status = status;
        CreatedAt = createdAt;
    }

    public string Id { get; set; }
    public string Operation { get; set; }
    public string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? ResultReference { get; set; }
}
