using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A row reserves one user/plan before the remote POST, including across app restarts.
public class SubscriptionEnrollment
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductFamilyHandle { get; set; } = null!;
    public string PlanHandle { get; set; } = null!;
    public string SiteKey { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public bool NeedsReview { get; set; }
}
