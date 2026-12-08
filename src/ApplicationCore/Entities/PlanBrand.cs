namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links a Maxio plan (product) to the catalog brand it belongs to. Maxio has no brand concept, so the shop keeps the link.
/// </summary>
public class PlanBrand
{
    public int MaxioProductId { get; set; }
    public int CatalogBrandId { get; set; }
}
