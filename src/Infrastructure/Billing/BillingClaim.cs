using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// A committed row is a dispatch fence. Provider billing state is never stored here.
public sealed class BillingClaim
{
    public string Reference { get; set; } = null!;
    public string Scope { get; set; } = null!;
    public string CustomerReference { get; set; } = null!;
    public string? PlanHandle { get; set; }
    public int? ProviderId { get; set; }
    public DateTimeOffset NextCheckAt { get; set; }
}
