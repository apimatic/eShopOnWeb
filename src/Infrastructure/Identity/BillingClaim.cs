namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Written before any provider-side creation. An unresolved claim is never resent.
public class BillingClaim
{
    public string Id { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string? ProductHandle { get; set; }
    public int? ProviderId { get; set; }
    public bool Complete { get; set; }
}
