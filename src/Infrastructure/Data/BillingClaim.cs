namespace Microsoft.eShopWeb.Infrastructure.Data;

// A durable, unique claim is written before a provider write. Unknown outcomes
// remain claimed until reconciliation finds the provider record.
public class BillingClaim
{
    public string Id { get; set; } = string.Empty;
}
