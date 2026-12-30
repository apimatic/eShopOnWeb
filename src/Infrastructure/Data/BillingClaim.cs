namespace Microsoft.eShopWeb.Infrastructure.Data;

// A claim is inserted before a provider write and retained until its result is known.
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public bool Complete { get; set; }
}
