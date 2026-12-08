namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links a Maxio plan (product handle) to the shop catalog brand it belongs to.
/// Maxio has no brand concept, so this link is application data. A row with
/// Status Pending is also the claim that stops two concurrent creations of the same plan.
/// </summary>
public class PlanBrand
{
    public const string Pending = "Pending";
    public const string Complete = "Complete";

    public string Handle { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
    public int? MaxioProductId { get; set; }
    public string Status { get; set; } = Pending;
}
