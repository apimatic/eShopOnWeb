namespace Microsoft.eShopWeb.Infrastructure.Data;

// The claim is committed before any provider write. Uncertain claims are retained.
public sealed class BillingClaim
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public bool Resolved { get; set; }
}
