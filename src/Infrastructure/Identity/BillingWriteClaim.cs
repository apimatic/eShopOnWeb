namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is persisted before a provider write and retained until its outcome is known.
public class BillingWriteClaim
{
    public string Id { get; set; } = null!;
    public string Status { get; set; } = "pending";
    public int? ProviderId { get; set; }
}
