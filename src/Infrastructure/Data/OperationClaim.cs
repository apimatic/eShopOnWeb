using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A durable claim on one billing operation, keyed by (Operation, Key). The primary key is what refuses the second claimant.
/// </summary>
public class OperationClaim
{
    public string Operation { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = ClaimStatus.Pending;
    public string? ResultRef { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class ClaimStatus
{
    public const string Pending = "Pending";
    public const string Settled = "Settled";
}
