namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A reservation is committed before contacting Maxio. An unresolved reservation is
// deliberately retained until the remote outcome can be established.
public class SubscriptionEnrollment
{
    public string Scope { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string UniquenessToken { get; set; } = null!;
}
