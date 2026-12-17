using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentOperationClaim
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentOperationClaim() {}

    public PaymentOperationClaim(string key, string operation, int? orderId)
    {
        Key = key;
        Operation = operation;
        OrderId = orderId;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string Key { get; private set; }
    public string Operation { get; private set; }
    public int? OrderId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
