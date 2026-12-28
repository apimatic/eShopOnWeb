namespace Microsoft.eShopWeb.Infrastructure.Data;

// A durable, pre-write claim. Pending claims are never automatically resent.
public class BillingClaim
{
    public string Id { get; set; } = null!;
    public int? ProviderId { get; set; }
}
