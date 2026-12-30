namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is inserted before a provider write. Pending rows are deliberately retained
// after uncertain outcomes so that another process cannot send the write again.
public class BillingClaim
{
    public string Id { get; set; } = null!;
    public int? ProviderId { get; set; }
}
