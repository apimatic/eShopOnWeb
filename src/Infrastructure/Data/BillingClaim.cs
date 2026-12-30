namespace Microsoft.eShopWeb.Infrastructure.Data;

// A committed claim precedes a provider write. It is retained until its result is known.
public class BillingClaim
{
    public string Key { get; set; } = null!;
    public bool Completed { get; set; }
}
