using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

// Pending operations are never reclaimed: a crash can leave the remote outcome unknown.
public enum SubscriptionOperationStatus
{
    Pending = 0,
    Completed = 1,
    OutcomeUnknown = 2
}

public class SubscriptionOperation
{
    public Guid Id { get; set; }
    public string Site { get; set; } = null!;
    public string IdentityUserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public SubscriptionOperationStatus Status { get; set; }
    public string? RemoteSubscriptionId { get; set; }
}
