using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Links a plan (a Maxio product) created through this API to its catalog brand.
/// The primary key (plan handle) is the claim against creating the same plan twice.
/// </summary>
public class PlanBrandLink
{
    public string Handle { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
    public int? MaxioProductId { get; set; }
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
