namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A null provider ID reserves an operation whose outcome is still unknown.
public class BillingClaim
{
    public required string Id { get; init; }
    public int? ProviderId { get; set; }
}
