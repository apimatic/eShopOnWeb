namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A subscription plan offered by this shop. The price and billing live in Maxio (the system of record);
/// this row records which Maxio product the shop offers and the catalog brand it belongs to.
/// </summary>
public class BillingPlan : BaseEntity
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
    /// <summary>Null while the claim on the handle is held and the Maxio product is not yet created.</summary>
    public int? MaxioProductId { get; set; }
    public System.DateTime CreatedUtc { get; set; } = System.DateTime.UtcNow;
}
