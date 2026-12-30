namespace Microsoft.eShopWeb.Infrastructure.Data;

// Persisted before an external write. A missing result is an unknown outcome, not permission to resend.
public class BillingClaim
{
    public string Id { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public int? ProviderId { get; set; }
}
