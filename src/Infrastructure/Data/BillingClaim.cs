namespace Microsoft.eShopWeb.Infrastructure.Data;

// A durable claim is written before contacting the billing provider.
public class BillingClaim
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public int? ProviderId { get; set; }
}
