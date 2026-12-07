using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class MaxioOperationClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public string Status { get; set; } = MaxioOperationClaimStatus.Pending;
    public string? Reference { get; set; }
}

public static class MaxioOperationClaimStatus
{
    public const string Pending = "pending";
    public const string Completed = "completed";
    public const string Unknown = "unknown";
}
