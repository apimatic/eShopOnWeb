namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A primary-key insert is the cross-process gate before a provider write.
public class BillingClaim
{
    public string Key { get; set; } = null!;
    public int? ProviderId { get; set; }
}
