namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation, not a copy of billing data. A pending reservation must
// never be resent: the remote operation may have succeeded despite a timeout.
public class SubscriptionEnrollment
{
    public int Id { get; set; }
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
