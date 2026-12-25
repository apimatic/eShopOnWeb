using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>A durable, application-owned claim made before a billing write is sent.</summary>
public class BillingClaim
{
    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    // Empty for customer claims; the offered product handle for subscription claims.
    public string ProductHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = "Pending";
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? LeaseToken { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public long Version { get; set; }
}
