using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum MaxioClaimStatus
{
    /// <summary>The Maxio write has been claimed and may be in flight.</summary>
    Pending = 0,
    /// <summary>The Maxio write is confirmed done.</summary>
    Complete = 1,
    /// <summary>The Maxio write failed ambiguously; the outcome must be re-read from Maxio.</summary>
    Unknown = 2
}

/// <summary>
/// Claim taken (primary key = the customer reference) before a Maxio customer is created,
/// so a second concurrent caller is refused by the store before it reaches Maxio.
/// </summary>
public class MaxioCustomerClaim
{
    public string Reference { get; set; } = string.Empty;
    public MaxioClaimStatus Status { get; set; }
    public int? MaxioCustomerId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Claim taken (primary key = reference|planHandle) before a Maxio subscription is created.
/// </summary>
public class MaxioSubscriptionClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public MaxioClaimStatus Status { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
}
