using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// An app-owned claim that a subscribe operation is in progress or complete. The claim's
/// primary key is what rejects a concurrent double-click before Maxio is called.
/// </summary>
public class SubscriptionClaim : BaseEntity, IAggregateRoot
{
    public string Key { get; private set; } = string.Empty;
    public string Status { get; private set; } = "pending";
    public string? ResultJson { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }

    private SubscriptionClaim()
    {
    }

    public SubscriptionClaim(string key, DateTimeOffset createdAtUtc)
    {
        Key = key;
        CreatedAtUtc = createdAtUtc;
    }

    public bool IsCompleted => Status == "completed";

    public void Complete(string resultJson, DateTimeOffset completedAtUtc)
    {
        Status = "completed";
        ResultJson = resultJson;
        CompletedAtUtc = completedAtUtc;
    }

    public void Release()
    {
        Status = "released";
        ResultJson = null;
    }
}
