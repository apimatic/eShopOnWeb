using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public enum BillingClaimKind
{
    Customer = 0,
    Subscription = 1
}

public enum BillingClaimStatus
{
    Claimed = 0,
    Writing = 1,
    Completed = 2,
    Unknown = 3
}

/// <summary>
/// Durable local claim and Maxio reference mapping. The compound key is enforced by SQL Server
/// and by EF Core's in-memory provider, so duplicate requests cannot both reach a Maxio write.
/// </summary>
public sealed class BillingClaim
{
    public string UserId { get; set; } = string.Empty;
    public BillingClaimKind Kind { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? ProviderId { get; set; }
    public BillingClaimStatus Status { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
