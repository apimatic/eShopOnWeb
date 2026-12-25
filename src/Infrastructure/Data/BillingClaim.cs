using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// This row is permission to dispatch one write, not a copy of Maxio billing state.
public sealed class BillingClaim
{
    public string Reference { get; init; } = null!;
    public string SiteScope { get; init; } = null!;
    public string UserId { get; init; } = null!;
    public string? PlanHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ResourceId { get; set; }
    public DateTimeOffset NextCheckAt { get; set; }
}
