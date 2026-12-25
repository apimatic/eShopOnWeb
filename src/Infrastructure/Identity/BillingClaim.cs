namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is committed before a provider write. A null remote id means its
// outcome must be reconciled by Reference, never blindly sent again.
public class BillingClaim
{
    public string Id { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public int? RemoteId { get; set; }
}
