using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class SubscriptionIdempotencyOperation
{
    private SubscriptionIdempotencyOperation() { }

    internal SubscriptionIdempotencyOperation(string key)
    {
        Key = key;
        Status = SubscriptionIdempotencyStatus.Started;
    }

    public string Key { get; private set; } = null!;
    public SubscriptionIdempotencyStatus Status { get; internal set; }
    public long? RemoteId { get; internal set; }
}
