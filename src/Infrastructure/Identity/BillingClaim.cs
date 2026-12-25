namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is inserted before contacting the billing provider. Pending claims are never resent.
public class BillingClaim
{
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string PlanHandle { get; set; } = "";
    public string Reference { get; set; } = "";
    public int? ProviderId { get; set; }
}
