namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is inserted before a remote write; an unresolved claim must never be re-sent.
public class BillingClaim
{
    public string Id { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public int? RemoteId { get; set; }
}
