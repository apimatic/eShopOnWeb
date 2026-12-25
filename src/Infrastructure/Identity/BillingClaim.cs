namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is inserted before a provider write. An unresolved claim is never resent.
public class BillingClaim
{
    public string Id { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? ProviderId { get; set; }
    public System.DateTimeOffset? LastReconciledAt { get; set; }
}
