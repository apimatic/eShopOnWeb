using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A claim on a plan handle while it is being created. The primary key (the handle) refuses a second creator.
/// </summary>
public class PlanClaim
{
    public string Handle { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
}
