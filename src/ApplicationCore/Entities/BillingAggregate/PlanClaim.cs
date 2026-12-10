namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Local record of a plan this shop offers. The primary key (the plan's Maxio product handle) doubles as the
/// claim that stops two staff members creating the same plan at once; it also holds the plan's catalog brand.
/// </summary>
public class PlanClaim
{
    public string Handle { get; set; } = string.Empty;
    public int BrandId { get; set; }
    public int? MaxioProductId { get; set; }
}
