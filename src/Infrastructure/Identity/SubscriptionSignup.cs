namespace Microsoft.eShopWeb.Infrastructure.Identity;

// An immutable reservation for one user's signup to one product. A reservation is
// kept after an ambiguous upstream failure until it can be reconciled.
public class SubscriptionSignup
{
    public string Id { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string UniquenessToken { get; set; } = null!;
    public long? SubscriptionId { get; set; }
}
