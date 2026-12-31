namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is inserted before any external write and retained after success or an uncertain outcome.
public class BillingClaim
{
    public string Key { get; set; } = null!;
    public int? ProviderId { get; set; }
}
