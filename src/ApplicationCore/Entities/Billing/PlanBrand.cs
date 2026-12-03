namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Maxio products have no brand; the app keeps the catalog brand of each plan it created.</summary>
public class PlanBrand
{
    public int MaxioProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
}
