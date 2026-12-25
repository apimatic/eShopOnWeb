namespace Microsoft.eShopWeb.Infrastructure.Data;

// A claim is inserted before a provider write and retained until its outcome is known.
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? ProviderId { get; set; }
    public string? PlanHandle { get; set; }
}
