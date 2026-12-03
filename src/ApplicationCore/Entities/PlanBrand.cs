namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maxio products carry no brand; this records which catalog brand a plan (Maxio product) belongs to.
/// </summary>
public class PlanBrand
{
    public int ProductId { get; set; }
    public int CatalogBrandId { get; set; }
}
