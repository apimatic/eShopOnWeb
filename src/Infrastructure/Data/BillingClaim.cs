using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A row is inserted before dispatch. A pending row may already exist at the provider.
public sealed class BillingClaim
{
    public string Reference { get; set; } = null!;
    public string Site { get; set; } = null!;
    public string CustomerReference { get; set; } = null!;
    public string? PlanHandle { get; set; }
    public int? ProviderId { get; set; }
    public DateTimeOffset LastCheckedAt { get; set; }

    // Reconciliation needs the subscription's ownership constraint even after a restart.
    public int? CustomerId { get; set; }
}
