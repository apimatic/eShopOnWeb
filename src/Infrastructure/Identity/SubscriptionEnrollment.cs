namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The reservation is written before contacting Maxio. An unresolved reservation must
// never be automatically replayed after Maxio's duplicate-prevention window.
public class SubscriptionEnrollment
{
    public string Site { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string UniquenessToken { get; set; } = null!;
    public long? SubscriptionId { get; set; }
}
