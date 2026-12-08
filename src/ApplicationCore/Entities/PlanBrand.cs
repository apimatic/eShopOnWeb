namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links a Maxio plan (product) created through this application to one of the shop's catalog brands.
/// Maxio's product has no brand field, so the link lives here.
/// </summary>
public class PlanBrand
{
    public int ProductId { get; set; }
    public int CatalogBrandId { get; set; }
}
