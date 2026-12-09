using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>In-flight claim: one subscribe per (shopper, plan handle) at a time. Removed once the outcome is known.</summary>
public class MaxioSubscribeClaim
{
    public string ShopperReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}

/// <summary>In-flight claim: one create-plan at a time per (brand, plan name). Removed once the outcome is known.</summary>
public class MaxioPlanClaim
{
    public int CatalogBrandId { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
