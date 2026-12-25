using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// One durable claim per identity: a second request cannot reach the provider.
public class SubscriptionClaim
{
    public string UserId { get; set; } = null!;
    public string PlanHandle { get; set; } = null!;
    public string CustomerReference { get; set; } = null!;
    public string SubscriptionReference { get; set; } = null!;
    public string Status { get; set; } = "customer_pending";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
