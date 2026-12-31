namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable pre-write claim. An unresolved claim must never be retried blindly.
public class BillingClaim
{
    public string Id { get; set; } = string.Empty;
    public int? ProviderId { get; set; }
}
