using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A permanent claim is acquired before the corresponding provider write.
public class BillingClaim
{
    public string Key { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string? PlanHandle { get; set; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
